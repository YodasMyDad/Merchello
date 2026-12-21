import { LitElement, html, css, nothing, live } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { UmbSorterController } from "@umbraco-cms/backoffice/sorter";
import { UMB_WORKSPACE_CONTEXT } from "@umbraco-cms/backoffice/workspace";
import { UMB_MODAL_MANAGER_CONTEXT, UMB_CONFIRM_MODAL } from "@umbraco-cms/backoffice/modal";
import type { UmbModalManagerContext } from "@umbraco-cms/backoffice/modal";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import type { UmbRoute, UmbRouterSlotChangeEvent, UmbRouterSlotInitEvent } from "@umbraco-cms/backoffice/router";
import type { MerchelloProductsWorkspaceContext } from "@products/contexts/products-workspace.context.js";
import type {
  ProductRootDetailDto,
  ProductOptionDto,
  ProductVariantDto,
  ProductOptionSettingsDto,
  ProductOptionValueDto,
  ProductTypeDto,
  ProductTagDto,
  UpdateProductRootDto,
  CreateProductRootDto,
  ProductViewDto,
  RichTextEditorValue,
  ShippingOptionExclusionDto,
  ElementTypeListItemDto,
} from "@products/types/product.types.js";
import type { TaxGroupDto } from "@orders/types/order.types.js";
import type { WarehouseListDto } from "@warehouses/types/warehouses.types.js";
import type { ProductFilterGroupDto } from "@filters/types/filters.types.js";
import type { ElementTypeDto, ElementTypeContainerDto } from "@products/types/element-type.types.js";
import { MerchelloApi } from "@api/merchello-api.js";
import "@products/components/product-element-properties.element.js";
import "@products/components/product-selling-plans-panel.element.js";
import type {
  SellingPlansChangeDetail,
  SellingPlansLoadedDetail,
} from "@products/components/product-selling-plans-panel.element.js";
import type { ElementPropertiesChangeDetail } from "@products/components/product-element-properties.element.js";
import { MERCHELLO_OPTION_EDITOR_MODAL } from "@products/modals/option-editor-modal.token.js";
import { MERCHELLO_VARIANT_BATCH_UPDATE_MODAL } from "@products/modals/variant-batch-update-modal.token.js";
import { MERCHELLO_CLONE_PRODUCT_MODAL } from "@products/modals/product-clone-modal.token.js";
import { badgeStyles } from "@shared/styles/badge.styles.js";
import { merchelloTableStyles } from "@shared/styles/table.styles.js";
import {
  getProductsListHref,
  getVariantDetailHref,
  navigateToProductDetail,
  navigateToProductsList,
  navigateToVariantDetail,
} from "@shared/utils/navigation.js";
import { formatCurrency, getCurrencyStep } from "@shared/utils/formatting.js";
import "@shared/components/editable-text-list.element.js";
import "@shared/components/actions-dropdown.element.js";
import "@shared/presence/editing-presence.element.js";

// Shared components
import "@products/components/variant-basic-info.element.js";
import "@products/components/variant-feed-settings.element.js";
import "@products/components/variant-stock-display.element.js";
import "@products/components/product-packages.element.js";
import "@products/components/product-filters.element.js";
import "@products/components/product-shipping-exclusions.element.js";
import "@products/components/product-warehouse-selector.element.js";
import "@products/components/product-bundle-panel.element.js";
import "@products/components/product-stores-panel.element.js";
import "@products/components/product-translations-panel.element.js";
import "@products/components/product-url-history-panel.element.js";
import type { PendingUrlCountChangeDetail } from "@products/components/product-url-history-panel.element.js";
import type {
  StockSettingsChangeDetail,
  StockValidationChangeDetail,
} from "@products/components/variant-stock-display.element.js";
import type { PackagesChangeDetail } from "@products/components/product-packages.element.js";
import type {
  BatchFiltersChangeDetail,
  FiltersChangeDetail,
} from "@products/components/product-filters.element.js";
import type { ShippingExclusionsChangeDetail } from "@products/components/product-shipping-exclusions.element.js";
import type { WarehouseSelectionChangeDetail } from "@products/components/product-warehouse-selector.element.js";

// Utility functions
import {
  validateProductRoot,
  validateVariant,
  formatValidationErrorMessage,
} from "@products/utils/validation.js";
import {
  getVariantOptionDescription,
  calculateEstimatedVariantCount,
  hasVariantWarnings,
  hasOptionWarnings,
  formatUrlAsBreadcrumb,
} from "@products/utils/variant-helpers.js";
import { getSelectedWarehouseSetupSummary } from "@products/utils/warehouse-setup.js";
import { getCurrencySymbol, isSimpleMode, subscribeStoreSettings } from "@api/store-settings.js";

import { UmbDataTypeDetailRepository } from "@umbraco-cms/backoffice/data-type";
import type { UmbPropertyDatasetElement, UmbPropertyValueData } from "@umbraco-cms/backoffice/property";
import { UmbPropertyEditorConfigCollection } from "@umbraco-cms/backoffice/property-editor";
import type {
  UmbPropertyEditorConfig,
  UmbPropertyEditorConfigCollection as UmbPropertyEditorConfigCollectionType,
} from "@umbraco-cms/backoffice/property-editor";
// Import TipTap component to register the custom element
import "@umbraco-cms/backoffice/tiptap";
// Import document type input for element type picker
import "@umbraco-cms/backoffice/document-type";
import "@property-editors/collection-picker/property-editor-ui-collection-picker.element.js";
import "@property-editors/google-shopping-category-picker/property-editor-ui-google-shopping-category-picker.element.js";
import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import { MerchelloPermissionsController } from "@permissions/controllers/permissions.controller.js";
import { MerchelloSaveShortcutController } from "@shared/controllers/save-shortcut.controller.js";
import { localizeStatusLabel, localizeTerm } from "@localization/utils/localize.js";

// ============================================
// Component
// ============================================

/**
 * Product detail editing component.
 *
 * The main component for creating and editing products. Handles:
 * - Product root data (name, description, images, SEO, etc.)
 * - Single-variant products (merged tabs for basic info, stock, feed, filters)
 * - Multi-variant products (variants tab with table of all variants)
 * - Product options (variant-generating and add-on options)
 * - Element Type custom content properties
 *
 * For multi-variant products, individual variants are edited via variant-detail.element.ts
 */
@customElement("merchello-product-detail")
export class MerchelloProductDetailElement extends UmbElementMixin(LitElement) {
  // ============================================
  // State: Loading & Errors
  // ============================================

  @state() private _product: ProductRootDetailDto | null = null;
  @state() private _isLoading = true;
  @state() private _isSaving = false;
  @state() private _isDeleting = false;
  @state() private _errorMessage: string | null = null;
  @state() private _validationAttempted = false;
  @state() private _fieldErrors: Record<string, string> = {};
  #permissions = new MerchelloPermissionsController(this);

  // ============================================
  // State: Tab Routing
  // ============================================

  @state() private _routes: UmbRoute[] = [];
  @state() private _routerPath?: string;
  @state() private _activePath = "";

  // ============================================
  // State: Form Data
  // ============================================

  /** Product root form data */
  @state() private _formData: Partial<ProductRootDetailDto> = {};

  /** Variant form data (for single-variant products) */
  @state() private _variantFormData: Partial<ProductVariantDto> = {};
  @state() private _variantFieldErrors: Record<string, string> = {};
  @state() private _selectedVariantIds: string[] = [];
  @state() private _variantSearchTerm = "";
  @state() private _inlineVariantEdits: Record<
    string,
    { sku?: string; price?: number; stockByWarehouse?: Record<string, number> }
  > = {};
  @state() private _inlineVariantRawInputs: Record<
    string,
    { price?: string; stockByWarehouse?: Record<string, string> }
  > = {};
  @state() private _inlineVariantFieldErrors: Record<
    string,
    { price?: string; stockByWarehouse?: Record<string, string> }
  > = {};
  @state() private _inlineVariantErrors: Record<string, string> = {};
  @state() private _inlineStockWarehouseId = "";
  @state() private _isSavingInlineVariants = false;
  @state() private _tagFeedback: string | null = null;
  @state() private _pendingUrlChangeCount: number | null = null;
  @state() private _seoHistoryRefreshToken = 0;
  @state() private _sellingPlansDirty = false;
  @state() private _selectedSellingPlanGroupIds: string[] | null = null;
  @state() private _originalSellingPlanGroupIds: string[] | null = null;
  @state() private _stockValidationErrors: Record<string, string> = {};

  // ============================================
  // State: Reference Data (dropdowns)
  // ============================================

  @state() private _taxGroups: TaxGroupDto[] = [];
  @state() private _productTypes: ProductTypeDto[] = [];
  @state() private _warehouses: WarehouseListDto[] = [];
  @state() private _knownVendors: string[] = [];
  @state() private _knownTags: ProductTagDto[] = [];
  @state() private _tagInput = "";
  @state() private _isSimpleMode = isSimpleMode();
  #unsubscribeStoreSettings?: () => void;
  @state() private _productViews: ProductViewDto[] = [];
  @state() private _optionSettings: ProductOptionSettingsDto | null = null;
  @state() private _elementTypes: ElementTypeListItemDto[] = [];

  // ============================================
  // State: Filters
  // ============================================

  @state() private _filterGroups: ProductFilterGroupDto[] = [];
  @state() private _assignedFilterIds: string[] = [];
  @state() private _originalAssignedFilterIds: string[] = [];
  @state() private _filterVariantCounts: Record<string, number> = {};
  @state() private _pendingAddFilterIds: string[] = [];
  @state() private _pendingRemoveFilterIds: string[] = [];
  @state() private _filtersLoadError: string | null = null;

  // Shipping exclusions state
  @state() private _shippingOptions: ShippingOptionExclusionDto[] = [];

  // ============================================
  // State: Element Type (custom content)
  // ============================================

  @state() private _elementType: ElementTypeDto | null = null;
  @state() private _elementPropertyValues: Record<string, unknown> = {};

  // ============================================
  // State: Description Editor
  // ============================================

  /** Configuration from Umbraco DataType for TipTap editor */
  @state() private _descriptionEditorConfig: UmbPropertyEditorConfigCollectionType | undefined = undefined;

  /** Collection picker configuration: 0 means unlimited selections */
  private readonly _collectionPickerConfig = new UmbPropertyEditorConfigCollection([
    { alias: "maxItems", value: 0 },
    { alias: "manualOnly", value: true },
  ]);

  /** Element type picker: allow one optional Element Type */
  private readonly _elementTypePickerConfig = new UmbPropertyEditorConfigCollection([
    { alias: "validationLimit", value: { min: 0, max: 1 } },
    { alias: "onlyPickElementTypes", value: true },
  ]);

  // ============================================
  // Private Members
  // ============================================

  /** Umbraco DataType repository for loading editor configuration */
  #dataTypeRepository = new UmbDataTypeDetailRepository(this);

  #workspaceContext?: MerchelloProductsWorkspaceContext;
  #modalManager?: UmbModalManagerContext;
  #notificationContext?: UmbNotificationContext;
  #saveShortcut?: MerchelloSaveShortcutController;
  #isConnected = false;
  #skipFormSyncOnce = false;
  #assignedFiltersRequestId = 0;

  #optionSorter = new UmbSorterController<ProductOptionDto>(this, {
    getUniqueOfElement: (el) => el.getAttribute("data-option-id") ?? "",
    getUniqueOfModel: (model) => model.id,
    identifier: "Merchello.ProductOptions.Sorter",
    itemSelector: ".option-card",
    containerSelector: ".options-list",
    onChange: ({ model }) => {
      const reordered = model.map((o, i) => ({ ...o, sortOrder: i }));
      this._formData = { ...this._formData, productOptions: reordered };
      this.#optionSorter.setModel(reordered);
    },
  });

  constructor() {
    super();
    this.#saveShortcut = new MerchelloSaveShortcutController(this, {
      onSave: () => this._handleSave(),
      canSave: () =>
        !this._isLoading &&
        !this._isSaving &&
        !this._isDeleting &&
        this.#permissions.has(MERCHELLO_PERMISSIONS.catalogWrite),
      isDirty: () => this._hasUnsavedChanges(),
      sameWorkspacePrefix: () => {
        if (this.#workspaceContext?.isNew) {
          return "edit/products/create/tab/";
        }
        return this._product?.id ? `edit/products/${this._product.id}/tab/` : undefined;
      },
    });
    this.#optionSorter.disable();
    this.consumeContext(UMB_WORKSPACE_CONTEXT, (context) => {
      this.#workspaceContext = context as MerchelloProductsWorkspaceContext;
      if (this.#workspaceContext) {
        this.#workspaceContext.registerEditorBridge(
          (path, value) => this._applyAiFieldChange(path, value),
          () => this._handleWorkspaceSubmit(),
        );
        this.observe(this.#workspaceContext.product, (product) => {
          if (this.#skipFormSyncOnce) {
            this.#skipFormSyncOnce = false;
            this._product = product ?? null;
            this._isLoading = !product;
            return;
          }
          this._product = product ?? null;
          this._pendingUrlChangeCount = null;
          if (product) {
            this._seoHistoryRefreshToken++;
            this._formData = { ...product };
            // Initialize shipping options from product data
            this._shippingOptions = product.availableShippingOptions ?? [];
            // Reset batch-selection and inline edit state when product reloads
            this._selectedVariantIds = [];
            this._inlineVariantEdits = {};
            this._inlineVariantRawInputs = {};
            this._inlineVariantFieldErrors = {};
            this._inlineVariantErrors = {};
            this._stockValidationErrors = {};
            this._sellingPlansDirty = false;
            this._selectedSellingPlanGroupIds = null;
            this._originalSellingPlanGroupIds = null;
            const firstVariantWarehouseId =
              product.variants.flatMap((v) => v.warehouseStock ?? [])[0]?.warehouseId ?? "";
            if (
              !this._inlineStockWarehouseId ||
              !product.variants.some((v) =>
                (v.warehouseStock ?? []).some((ws) => ws.warehouseId === this._inlineStockWarehouseId),
              )
            ) {
              this._inlineStockWarehouseId = firstVariantWarehouseId;
            }
            // For single-variant products, populate variant form data
            if (product.variants.length === 1) {
              this._variantFormData = { ...product.variants[0] };
            }
            // Load filters for both single-variant and multi-variant products
            void this._loadAssignedFilters();
            // Load element property values from product
            if (product.elementProperties) {
              this._elementPropertyValues = { ...product.elementProperties };
            }
          }
          this._isLoading = !product;
        }, '_product');

        // Observe element type
        this.observe(this.#workspaceContext.elementType, (elementType) => {
          this._elementType = elementType;
        }, '_elementType');

        // Observe element property values
        this.observe(this.#workspaceContext.elementPropertyValues, (values) => {
          this._elementPropertyValues = values;
        }, '_elementPropertyValues');

        // Observe filter groups from centralized context
        this.observe(this.#workspaceContext.filterGroups, (groups) => {
          this._filterGroups = groups;
        }, '_filterGroups');
      }
    });
    this.consumeContext(UMB_MODAL_MANAGER_CONTEXT, (context) => {
      this.#modalManager = context;
    });
    this.consumeContext(UMB_NOTIFICATION_CONTEXT, (context) => {
      this.#notificationContext = context;
    });
  }

  override connectedCallback(): void {
    super.connectedCallback();
    this.#isConnected = true;
    this.#unsubscribeStoreSettings = subscribeStoreSettings((settings) => {
      this._isSimpleMode = settings.isSimpleMode;
    });
    this._loadReferenceData();
    this._createRoutes();
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    this.#isConnected = false;
    this.#unsubscribeStoreSettings?.();
    this.#unsubscribeStoreSettings = undefined;
    this.#workspaceContext?.unregisterEditorBridge();
  }

  override updated(changedProperties: Map<string, unknown>): void {
    super.updated(changedProperties);
    if (
      changedProperties.has("_formData") ||
      changedProperties.has("_variantFormData") ||
      changedProperties.has("_elementPropertyValues")
    ) {
      this.#workspaceContext?.syncDraft(
        this._formData,
        this._isSingleVariant() ? this._variantFormData : undefined,
        this._elementPropertyValues,
      );
    }
  }

  /**
   * Stages a field update requested by Umbraco.AI Prompts or Contextual Copilot
   * directly into the live product form without persisting until the user saves.
   */
  private _applyAiFieldChange(path: string, value: unknown): { success: boolean; error?: string } {
    const normalizedPath = path.trim();
    if (!normalizedPath) {
      return { success: false, error: "Property path is required." };
    }

    switch (normalizedPath) {
      case "rootName":
        this._formData = { ...this._formData, rootName: this._getStringFromPropertyValue(value) };
        return { success: true };
      case "description":
        this._formData = { ...this._formData, description: this._serializeDescriptionPropertyValue(value) };
        return { success: true };
      case "rootUrl":
        this._formData = { ...this._formData, rootUrl: this._getStringFromPropertyValue(value) || null };
        return { success: true };
      case "pageTitle":
        this._formData = { ...this._formData, pageTitle: this._getStringFromPropertyValue(value) || null };
        return { success: true };
      case "metaDescription":
        this._formData = { ...this._formData, metaDescription: this._getStringFromPropertyValue(value) || null };
        return { success: true };
      case "canonicalUrl":
        this._formData = { ...this._formData, canonicalUrl: this._getStringFromPropertyValue(value) || null };
        return { success: true };
      case "noIndex":
        this._formData = { ...this._formData, noIndex: Boolean(value) };
        return { success: true };
      case "shoppingFeedBrand":
        this._formData = { ...this._formData, shoppingFeedBrand: this._getStringFromPropertyValue(value).trim() || null };
        return { success: true };
      case "shoppingFeedCondition":
        this._formData = {
          ...this._formData,
          shoppingFeedCondition: this._getStringFromPropertyValue(value).trim().toLowerCase() || "new",
        };
        return { success: true };
      case "googleShoppingFeedCategory":
        this._formData = {
          ...this._formData,
          googleShoppingFeedCategory: this._getStringFromPropertyValue(value) || null,
        };
        return { success: true };
      case "isDigitalProduct":
        this._formData = { ...this._formData, isDigitalProduct: Boolean(value) };
        return { success: true };
      case "sku":
      case "hsCode":
        if (!this._isSingleVariant()) {
          return { success: false, error: `Field "${normalizedPath}" belongs to individual variants on multi-variant products.` };
        }
        this._variantFormData = {
          ...this._variantFormData,
          [normalizedPath]: this._getStringFromPropertyValue(value) || null,
        };
        return { success: true };
      case "price":
      case "costOfGoods":
      case "previousPrice": {
        if (!this._isSingleVariant()) {
          return { success: false, error: `Field "${normalizedPath}" belongs to individual variants on multi-variant products.` };
        }
        const numeric = typeof value === "number" ? value : Number(value);
        if (Number.isNaN(numeric) || numeric < 0) {
          return { success: false, error: `Invalid numeric value for "${normalizedPath}".` };
        }
        this._variantFormData = { ...this._variantFormData, [normalizedPath]: numeric };
        return { success: true };
      }
      case "onSale":
        if (!this._isSingleVariant()) {
          return { success: false, error: 'Field "onSale" belongs to individual variants on multi-variant products.' };
        }
        this._variantFormData = { ...this._variantFormData, onSale: Boolean(value) };
        return { success: true };
      default: {
        // Check custom Element Type properties (supporting either "alias" or "elementProperties.alias")
        const elementAlias = normalizedPath.startsWith("elementProperties.")
          ? normalizedPath.slice("elementProperties.".length)
          : normalizedPath;
        const elementProp = this._elementType?.properties.find(
          (p) => p.alias.toLowerCase() === elementAlias.toLowerCase(),
        );
        if (elementProp) {
          const nextValues = { ...this._elementPropertyValues, [elementProp.alias]: value };
          this._elementPropertyValues = nextValues;
          this.#workspaceContext?.setElementPropertyValues(nextValues);
          return { success: true };
        }
        return { success: false, error: `Unsupported product property "${normalizedPath}".` };
      }
    }
  }

  private async _handleWorkspaceSubmit(): Promise<void> {
    if (!this._validateForm()) {
      const errorMessages = [
        ...Object.values(this._fieldErrors),
        ...Object.values(this._variantFieldErrors),
      ].filter(Boolean);
      throw new Error(errorMessages.join("; ") || "Product validation failed.");
    }
    await this._handleSave();
    if (this._errorMessage) {
      throw new Error(this._errorMessage);
    }
  }

  private async _loadReferenceData(): Promise<void> {
    try {
      // Load filter groups from centralized context (shared with variant-detail)
      this.#workspaceContext?.loadFilterGroups();

      const [
        taxGroups,
        productTypes,
        warehouses,
        optionSettings,
        descriptionEditorSettings,
        productViews,
        elementTypes,
        knownVendors,
        knownTags,
      ] = await Promise.all([
        MerchelloApi.getTaxGroups(),
        MerchelloApi.getProductTypes(),
        MerchelloApi.getWarehousesList(),
        MerchelloApi.getProductOptionSettings(),
        MerchelloApi.getDescriptionEditorSettings(),
        MerchelloApi.getProductViews(),
        MerchelloApi.getElementTypes(),
        MerchelloApi.getProductVendors(undefined, 100),
        MerchelloApi.getProductTags(undefined, 100),
      ]);

      // Prevent state updates if component was disconnected during async operation
      if (!this.#isConnected) return;

      if (taxGroups.data) this._taxGroups = taxGroups.data;
      if (productTypes.data) this._productTypes = productTypes.data;
      if (warehouses.data) this._warehouses = warehouses.data;
      if (optionSettings.data) this._optionSettings = optionSettings.data;
      if (productViews.data) this._productViews = productViews.data;
      if (elementTypes.data) this._elementTypes = elementTypes.data;
      if (knownVendors.data) this._knownVendors = knownVendors.data;
      if (knownTags.data) this._knownTags = knownTags.data;
      // Load DataType configuration using Umbraco's repository (handles auth automatically)
      if (descriptionEditorSettings.data?.dataTypeKey) {
        await this._loadDataTypeConfig(descriptionEditorSettings.data.dataTypeKey);
        // Check again after async operation
        if (!this.#isConnected) return;
      }

    } catch {
      // Component will still function but with limited options
    }
  }

  /**
   * Loads filters assigned to the current product (single-variant direct list
   * or multi-variant aggregated assignment counts).
   */
  private async _loadAssignedFilters(): Promise<void> {
    if (!this._product || this.#workspaceContext?.isNew) return;
    const requestId = ++this.#assignedFiltersRequestId;
    this._filtersLoadError = null;

    if (this._isSingleVariant()) {
      const variantId = this._product.variants[0]?.id;
      if (!variantId) return;

      const { data, error } = await MerchelloApi.getFiltersForProduct(variantId);
      if (!this.#isConnected || requestId !== this.#assignedFiltersRequestId) return;

      if (error) {
        this._filtersLoadError =
          error.message ||
          localizeTerm(this, "merchelloProducts_failedToLoadFilters", "Failed to load assigned filters.");
        return;
      }

      if (data) {
        const filterIds = data.map((f) => f.id);
        this._assignedFilterIds = filterIds;
        this._originalAssignedFilterIds = [...filterIds];
        this._filterVariantCounts = {};
        this._pendingAddFilterIds = [];
        this._pendingRemoveFilterIds = [];
      }
      return;
    }

    const { data, error } = await MerchelloApi.getProductRootFiltersSummary(this._product.id);
    if (!this.#isConnected || requestId !== this.#assignedFiltersRequestId) return;

    if (error) {
      this._filtersLoadError =
        error.message ||
        localizeTerm(this, "merchelloProducts_failedToLoadFilters", "Failed to load assigned filters.");
      return;
    }

    if (data) {
      const counts: Record<string, number> = {};
      for (const assignment of data.filterAssignments) {
        counts[assignment.filterId] = assignment.assignedVariantCount;
      }
      this._filterVariantCounts = counts;
      this._pendingAddFilterIds = [];
      this._pendingRemoveFilterIds = [];
    }
  }

  /**
   * Fetches the DataType configuration using Umbraco's DataType repository.
   * This handles authentication automatically through Umbraco's internal mechanisms.
   */
  private async _loadDataTypeConfig(dataTypeKey: string): Promise<void> {
    try {
      // Request the DataType through Umbraco's repository (handles auth)
      const { error } = await this.#dataTypeRepository.requestByUnique(dataTypeKey);

      if (error) {
        this._setFallbackEditorConfig();
        return;
      }

      // Observe the DataType to get its configuration
      this.observe(
        await this.#dataTypeRepository.byUnique(dataTypeKey),
        (dataType) => {
          if (!this.#isConnected) return;
          
          if (!dataType) {
            this._setFallbackEditorConfig();
            return;
          }

          this._descriptionEditorConfig = new UmbPropertyEditorConfigCollection(dataType.values);
        },
        '_observeDescriptionDataType',
      );
    } catch {
      this._setFallbackEditorConfig();
    }
  }

  /**
   * Sets a fallback editor configuration if the DataType cannot be loaded.
   */
  private _setFallbackEditorConfig(): void {
    this._descriptionEditorConfig = new UmbPropertyEditorConfigCollection([
      {
        alias: "toolbar",
        value: [
          [
            ["Umb.Tiptap.Toolbar.Bold", "Umb.Tiptap.Toolbar.Italic", "Umb.Tiptap.Toolbar.Underline"],
            ["Umb.Tiptap.Toolbar.BulletList", "Umb.Tiptap.Toolbar.OrderedList"],
            ["Umb.Tiptap.Toolbar.Link", "Umb.Tiptap.Toolbar.Unlink"],
          ],
        ],
      },
      {
        alias: "extensions",
        value: [
          "Umb.Tiptap.RichTextEssentials",
          "Umb.Tiptap.Bold",
          "Umb.Tiptap.Italic",
          "Umb.Tiptap.Underline",
          "Umb.Tiptap.Link",
          "Umb.Tiptap.BulletList",
          "Umb.Tiptap.OrderedList",
        ],
      },
    ]);
  }

  /**
   * Creates routes for tab navigation.
   * The router-slot is hidden via CSS - we use it purely for URL tracking.
   * Content is rendered inline based on _getActiveTab().
   */
  private _createRoutes(): void {
    // Simple stub component - router-slot is hidden, content rendered inline
    const stubComponent = (): HTMLElement => document.createElement("div");

    this._routes = [
      {
        path: "tab/details",
        component: stubComponent,
      },
      {
        path: "tab/basic-info",
        component: stubComponent,
      },
      {
        path: "tab/media",
        component: stubComponent,
      },
      {
        path: "tab/shipping",
        component: stubComponent,
      },
      {
        path: "tab/seo",
        component: stubComponent,
      },
      {
        path: "tab/feed",
        component: stubComponent,
      },
      {
        path: "tab/stock",
        component: stubComponent,
      },
      {
        path: "tab/variants",
        component: stubComponent,
      },
      {
        path: "tab/options",
        component: stubComponent,
      },
      {
        path: "tab/filters",
        component: stubComponent,
      },
      // Element Type content tabs (dynamic based on configuration)
      {
        path: "tab/content",
        component: stubComponent,
      },
      {
        path: "tab/content-:tabId",
        component: stubComponent,
      },
      {
        path: "",
        redirectTo: "tab/details",
      },
      {
        path: "**",
        redirectTo: "tab/details",
      },
    ];
  }

  /**
   * Gets the currently active tab based on the route path
   */
  private _getActiveTab(): string {
    if (this._activePath.includes("tab/basic-info")) return "basic-info";
    if (this._activePath.includes("tab/media")) return "media";
    if (this._activePath.includes("tab/shipping")) return "shipping";
    if (this._activePath.includes("tab/seo")) return "seo";
    if (this._activePath.includes("tab/feed")) return "feed";
    if (this._activePath.includes("tab/stock")) return "stock";
    if (this._activePath.includes("tab/variants")) return "variants";
    if (this._activePath.includes("tab/options")) return "options";
    if (this._activePath.includes("tab/filters")) return "filters";
    // Handle Element Type content tabs
    if (this._activePath.includes("tab/content-")) {
      // Extract the tab ID from path like "tab/content-{guid}"
      const match = this._activePath.match(/tab\/content-([a-f0-9-]+)/i);
      if (match) return `content-${match[1]}`;
    }
    if (this._activePath.includes("tab/content")) return "content";
    return "details";
  }

  /**
   * Gets Element Type tabs (containers of type "Tab" at the root level)
   */
  private _getElementTypeTabs(): ElementTypeContainerDto[] {
    if (!this._elementType) return [];
    return this._elementType.containers
      .filter(c => c.type === "Tab" && !c.parentId)
      .sort((a, b) => a.sortOrder - b.sortOrder);
  }

  /**
   * Checks if the current active tab is a content tab
   */
  private _isContentTab(tab: string): boolean {
    return tab === "content" || tab.startsWith("content-");
  }

  /**
   * Gets the Element Type tab ID from the active tab string
   */
  private _getContentTabId(tab: string): string | undefined {
    if (tab === "content") return undefined;
    if (tab.startsWith("content-")) return tab.replace("content-", "");
    return undefined;
  }

  /**
   * Checks if there are validation errors on the details tab
   */
  private _hasDetailsErrors(): boolean {
    return !!(
      this._fieldErrors.rootName ||
      this._fieldErrors.taxGroupId ||
      this._fieldErrors.productTypeId ||
      this._fieldErrors.warehouseIds ||
      this._fieldErrors.unpublishAtUtc
    );
  }

  private _hasStockValidationErrors(): boolean {
    return Object.keys(this._stockValidationErrors).length > 0;
  }

  private _formatDateTimeLocal(isoString: string | null | undefined): string {
    if (!isoString) return "";
    const trimmed = isoString.trim();
    if (!trimmed) return "";
    const normalized = /Z$|[+-]\d{2}:\d{2}$/i.test(trimmed) ? trimmed : `${trimmed}Z`;
    const date = new Date(normalized);
    if (Number.isNaN(date.getTime())) return "";
    const year = date.getFullYear();
    const month = String(date.getMonth() + 1).padStart(2, "0");
    const day = String(date.getDate()).padStart(2, "0");
    const hours = String(date.getHours()).padStart(2, "0");
    const minutes = String(date.getMinutes()).padStart(2, "0");
    return `${year}-${month}-${day}T${hours}:${minutes}`;
  }

  private _handleScheduleDateChange(field: "publishAtUtc" | "unpublishAtUtc", rawValue: string): void {
    const trimmed = rawValue.trim();
    if (!trimmed) {
      this._formData = { ...this._formData, [field]: null };
    } else {
      const parsed = new Date(trimmed);
      if (!Number.isNaN(parsed.getTime())) {
        this._formData = { ...this._formData, [field]: parsed.toISOString() };
      }
    }
    if (this._fieldErrors.unpublishAtUtc) {
      const { unpublishAtUtc: _removed, ...rest } = this._fieldErrors;
      this._fieldErrors = rest;
    }
  }

  /**
   * Checks if this product has only one variant (simple product)
   * Single-variant products show merged tabs instead of the Variants tab
   */
  private _isSingleVariant(): boolean {
    return (this._product?.variants.length ?? 0) === 1;
  }

  /**
   * Checks if there are validation errors on the basic info tab (single-variant mode)
   */
  private _hasBasicInfoErrors(): boolean {
    return !!(this._variantFieldErrors.sku || this._variantFieldErrors.price);
  }

  private _getSelectedWarehouseSetupSummary(): {
    selectedCount: number;
    selectedNeedsSetupCount: number;
    missingSelectedIdsCount: number;
  } {
    return getSelectedWarehouseSetupSummary(
      this._warehouses,
      this._formData.warehouseIds ?? []
    );
  }

  private _hasSelectedWarehouseSetupWarnings(): boolean {
    if (this._isSimpleMode || this._formData.isDigitalProduct) return false;

    const summary = this._getSelectedWarehouseSetupSummary();
    return summary.selectedNeedsSetupCount > 0 || summary.missingSelectedIdsCount > 0;
  }

  /**
   * Gets validation hint for a specific tab
   */
  private _getTabHint(tab: "details" | "variants" | "options"): {
    color: "danger" | "warning";
    attention?: boolean;
  } | null {
    if (tab === "details" && this._validationAttempted && this._hasDetailsErrors()) {
      return { color: "danger", attention: true };
    }
    if (tab === "details" && this._hasSelectedWarehouseSetupWarnings()) {
      return { color: "warning" };
    }
    if (tab === "variants" && this._hasVariantWarnings()) {
      return { color: "warning" };
    }
    if (tab === "options" && this._hasOptionWarnings()) {
      return { color: "warning" };
    }
    return null;
  }

  private _handleInputChange(field: keyof ProductRootDetailDto, value: string): void {
    this._formData = { ...this._formData, [field]: value };
  }

  private _getCollectionPickerValue(): string | undefined {
    const collectionIds = this._formData.collectionIds ?? [];
    return collectionIds.length > 0 ? collectionIds.join(",") : undefined;
  }

  private _toPropertyValueMap(values: UmbPropertyValueData[]): Record<string, unknown> {
    const map: Record<string, unknown> = {};
    for (const value of values) {
      map[value.alias] = value.value;
    }
    return map;
  }

  private _getStringFromPropertyValue(value: unknown): string {
    if (typeof value === "string") return value;
    return "";
  }

  private _getFirstDropdownValue(value: unknown): string {
    if (Array.isArray(value)) {
      const first = value.find((x) => typeof x === "string");
      return typeof first === "string" ? first : "";
    }
    if (typeof value === "string") return value;
    return "";
  }

  private _getStringArrayFromPropertyValue(value: unknown): string[] {
    if (Array.isArray(value)) {
      return value
        .filter((x): x is string => typeof x === "string")
        .map((x) => x.trim())
        .filter(Boolean);
    }
    if (typeof value === "string") {
      return value
        .split(",")
        .map((x) => x.trim())
        .filter(Boolean);
    }
    return [];
  }

  private _getMediaKeysFromPropertyValue(value: unknown): string[] {
    if (!Array.isArray(value)) return [];

    return value
      .map((entry) => {
        if (!entry || typeof entry !== "object") return "";
        const mediaEntry = entry as { mediaKey?: unknown; key?: unknown };
        if (typeof mediaEntry.mediaKey === "string" && mediaEntry.mediaKey) return mediaEntry.mediaKey;
        if (typeof mediaEntry.key === "string" && mediaEntry.key) return mediaEntry.key;
        return "";
      })
      .filter(Boolean);
  }

  private _createMediaPickerValue(keys: string[]): Array<{ key: string; mediaKey: string }> {
    return keys.map((key) => ({ key, mediaKey: key }));
  }

  private _getDescriptionPropertyValue(): RichTextEditorValue {
    const description = this._formData.description;
    if (!description) {
      return {
        markup: "",
        blocks: null,
      };
    }

    try {
      const parsed = JSON.parse(description) as Partial<RichTextEditorValue>;
      if (typeof parsed?.markup === "string" || parsed?.blocks !== undefined) {
        return {
          markup: parsed.markup ?? "",
          blocks: parsed.blocks ?? null,
        };
      }
    } catch {
      // Backwards compatibility: treat plain stored HTML as markup.
    }

    return {
      markup: description,
      blocks: null,
    };
  }

  private _serializeDescriptionPropertyValue(value: unknown): string | null {
    if (value === null || value === undefined) return null;

    if (typeof value === "string") {
      return JSON.stringify({
        markup: value,
        blocks: null,
      } satisfies RichTextEditorValue);
    }

    if (typeof value === "object") {
      const parsed = value as Partial<RichTextEditorValue>;
      if (typeof parsed.markup === "string" || parsed.blocks !== undefined) {
        return JSON.stringify({
          markup: parsed.markup ?? "",
          blocks: parsed.blocks ?? null,
        } satisfies RichTextEditorValue);
      }
      return JSON.stringify(value);
    }

    return null;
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

    const alias = selectedType?.alias ?? null;
    const currentAlias = this._formData.elementTypeAlias ?? null;

    if (alias === currentAlias) return;

    this._formData = { ...this._formData, elementTypeAlias: alias };
    this._elementPropertyValues = {};
    this.#workspaceContext?.setElementPropertyValues({});
    await this.#workspaceContext?.loadElementType(alias);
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

  private _getViewOptions(): Array<{ name: string; value: string; selected?: boolean }> {
    const selectedViewAlias = this._formData.viewAlias ?? "";

    return [
      {
        name: localizeTerm(this, "merchelloProducts_viewDefaultAuto", "Default (auto)"),
        value: "",
        selected: selectedViewAlias === "",
      },
      ...this._productViews.map((view) => ({
        name: view.alias,
        value: view.alias,
        selected: view.alias === selectedViewAlias,
      })),
    ];
  }

  private _getDetailsDatasetValue(): UmbPropertyValueData[] {
    const elementTypeKey = this._getElementTypeSelectionKey();

    return [
      { alias: "rootName", value: this._formData.rootName ?? "" },
      { alias: "taxGroupId", value: this._formData.taxGroupId ? [this._formData.taxGroupId] : [] },
      { alias: "elementTypeAlias", value: elementTypeKey },
      { alias: "isDigitalProduct", value: this._formData.isDigitalProduct ?? false },
      { alias: "description", value: this._getDescriptionPropertyValue() },
    ];
  }

  private _getCategorisationDatasetValue(): UmbPropertyValueData[] {
    return [
      { alias: "productTypeId", value: this._formData.productTypeId ? [this._formData.productTypeId] : [] },
      { alias: "collectionIds", value: this._getCollectionPickerValue() },
      { alias: "googleShoppingFeedCategory", value: this._formData.googleShoppingFeedCategory ?? "" },
    ];
  }

  private _getRootFeedDatasetValue(): UmbPropertyValueData[] {
    return [
      { alias: "shoppingFeedBrand", value: this._formData.shoppingFeedBrand ?? "" },
      { alias: "shoppingFeedCondition", value: this._formData.shoppingFeedCondition ?? "new" },
    ];
  }

  private _getMediaDatasetValue(): UmbPropertyValueData[] {
    return [
      {
        alias: "rootImages",
        value: this._createMediaPickerValue(this._formData.rootImages ?? []),
      },
    ];
  }

  private _getDigitalDeliveryMethodConfig(): UmbPropertyEditorConfig {
    return [
      {
        alias: "items",
        value: [
          {
            name: localizeTerm(
              this,
              "merchelloProducts_deliveryInstantDownload",
              "Instant Download (customer portal & confirmation)",
            ),
            value: "InstantDownload",
          },
          {
            name: localizeTerm(
              this,
              "merchelloProducts_deliveryEmailDelivered",
              "Email Delivered (secure links emailed after payment)",
            ),
            value: "EmailDelivered",
          },
        ],
      },
    ];
  }

  private _getDigitalDeliveryDatasetValue(): UmbPropertyValueData[] {
    return [
      {
        alias: "digitalDeliveryMethod",
        value: [this._formData.digitalDeliveryMethod || "InstantDownload"],
      },
      {
        alias: "digitalFileIds",
        value: this._createMediaPickerValue(this._formData.digitalFileIds ?? []),
      },
      {
        alias: "downloadLinkExpiryDays",
        value: this._formData.downloadLinkExpiryDays ?? 0,
      },
      {
        alias: "maxDownloadsPerLink",
        value: this._formData.maxDownloadsPerLink ?? 0,
      },
    ];
  }

  private _handleDigitalDeliveryDatasetChange(e: Event): void {
    const dataset = e.target as UmbPropertyDatasetElement;
    const values = this._toPropertyValueMap(dataset.value ?? []);

    const parseOptionalNonNegativeInt = (raw: unknown): number | null => {
      if (raw === "" || raw === null || raw === undefined) return 0;
      const num = typeof raw === "number" ? raw : Number.parseInt(String(raw), 10);
      return Number.isFinite(num) && num >= 0 ? Math.floor(num) : 0;
    };

    const deliveryMethod = this._getFirstDropdownValue(values.digitalDeliveryMethod) || "InstantDownload";
    this._formData = {
      ...this._formData,
      digitalDeliveryMethod: deliveryMethod,
      digitalFileIds: this._getMediaKeysFromPropertyValue(values.digitalFileIds),
      downloadLinkExpiryDays: parseOptionalNonNegativeInt(values.downloadLinkExpiryDays),
      maxDownloadsPerLink: parseOptionalNonNegativeInt(values.maxDownloadsPerLink),
    };
  }

  private _getSeoDatasetValue(): UmbPropertyValueData[] {
    return [
      { alias: "rootUrl", value: this._formData.rootUrl ?? "" },
      { alias: "pageTitle", value: this._formData.pageTitle ?? "" },
      { alias: "metaDescription", value: this._formData.metaDescription ?? "" },
      { alias: "canonicalUrl", value: this._formData.canonicalUrl ?? "" },
      { alias: "noIndex", value: this._formData.noIndex ?? false },
    ];
  }

  private _getSocialDatasetValue(): UmbPropertyValueData[] {
    return [
      {
        alias: "openGraphImage",
        value: this._formData.openGraphImage
          ? this._createMediaPickerValue([this._formData.openGraphImage])
          : [],
      },
    ];
  }

  private _handleDetailsDatasetChange(e: Event): void {
    const dataset = e.target as UmbPropertyDatasetElement;
    const values = this._toPropertyValueMap(dataset.value ?? []);

    this._formData = {
      ...this._formData,
      rootName: this._getStringFromPropertyValue(values.rootName),
      taxGroupId: this._getFirstDropdownValue(values.taxGroupId),
      isDigitalProduct: Boolean(values.isDigitalProduct),
      description: this._serializeDescriptionPropertyValue(values.description),
    };

    void this._setElementTypeAliasFromSelectionValue(values.elementTypeAlias);
  }

  private _handleViewAliasChange(e: Event): void {
    const viewAlias = (e.target as HTMLSelectElement).value;
    this._formData = { ...this._formData, viewAlias: viewAlias || null };
  }

  private _handleCategorisationDatasetChange(e: Event): void {
    const dataset = e.target as UmbPropertyDatasetElement;
    const values = this._toPropertyValueMap(dataset.value ?? []);

    this._formData = {
      ...this._formData,
      productTypeId: this._getFirstDropdownValue(values.productTypeId),
      collectionIds: this._getStringArrayFromPropertyValue(values.collectionIds),
      googleShoppingFeedCategory: this._getStringFromPropertyValue(values.googleShoppingFeedCategory) || null,
    };
  }

  private _handleRootFeedDatasetChange(e: Event): void {
    const dataset = e.target as UmbPropertyDatasetElement;
    const values = this._toPropertyValueMap(dataset.value ?? []);
    const brand = this._getStringFromPropertyValue(values.shoppingFeedBrand).trim();
    const condition = this._getStringFromPropertyValue(values.shoppingFeedCondition).trim().toLowerCase();

    this._formData = {
      ...this._formData,
      shoppingFeedBrand: brand || null,
      shoppingFeedCondition: condition || "new",
    };
  }

  private _handleWarehouseToggle(warehouseId: string, checked: boolean): void {
    const warehouseIds = this._formData.warehouseIds ?? [];
    const hasWarehouse = warehouseIds.includes(warehouseId);
    const nextWarehouseIds = checked
      ? (hasWarehouse ? warehouseIds : [...warehouseIds, warehouseId])
      : warehouseIds.filter((id) => id !== warehouseId);

    this._formData = { ...this._formData, warehouseIds: nextWarehouseIds };

    if (this._fieldErrors.warehouseIds) {
      const { warehouseIds: _warehouseIdsError, ...rest } = this._fieldErrors;
      this._fieldErrors = rest;
    }
  }

  private _handleWarehouseSelectionChange(e: CustomEvent<WarehouseSelectionChangeDetail>): void {
    this._handleWarehouseToggle(e.detail.warehouseId, e.detail.checked);
  }

  private _handleMediaDatasetChange(e: Event): void {
    const dataset = e.target as UmbPropertyDatasetElement;
    const values = this._toPropertyValueMap(dataset.value ?? []);

    this._formData = {
      ...this._formData,
      rootImages: this._getMediaKeysFromPropertyValue(values.rootImages),
    };
  }

  private _handleSeoDatasetChange(e: Event): void {
    const dataset = e.target as UmbPropertyDatasetElement;
    const values = this._toPropertyValueMap(dataset.value ?? []);

    this._formData = {
      ...this._formData,
      rootUrl: this._getStringFromPropertyValue(values.rootUrl) || null,
      pageTitle: this._getStringFromPropertyValue(values.pageTitle) || null,
      metaDescription: this._getStringFromPropertyValue(values.metaDescription) || null,
      canonicalUrl: this._getStringFromPropertyValue(values.canonicalUrl) || null,
      noIndex: Boolean(values.noIndex),
    };
  }

  private _handleSocialDatasetChange(e: Event): void {
    const dataset = e.target as UmbPropertyDatasetElement;
    const values = this._toPropertyValueMap(dataset.value ?? []);
    const openGraphImage = this._getMediaKeysFromPropertyValue(values.openGraphImage)[0] ?? null;

    this._formData = {
      ...this._formData,
      openGraphImage,
    };
  }

  private _hasUnsavedChanges(): boolean {
    if (!this._product || this._isSaving || this._isDeleting) return false;

    if (
      Object.keys(this._inlineVariantEdits).length > 0 ||
      Object.keys(this._inlineVariantRawInputs).length > 0 ||
      this._tagInput.trim().length > 0 ||
      this._pendingAddFilterIds.length > 0 ||
      this._pendingRemoveFilterIds.length > 0
    ) {
      return true;
    }

    const p = this._product;
    const f = this._formData;
    const scalarChanged =
      (f.rootName ?? "") !== (p.rootName ?? "") ||
      (f.vendor ?? "") !== (p.vendor ?? "") ||
      (f.description ?? "") !== (p.description ?? "") ||
      (f.rootUrl ?? "") !== (p.rootUrl ?? "") ||
      (f.pageTitle ?? "") !== (p.pageTitle ?? "") ||
      (f.metaDescription ?? "") !== (p.metaDescription ?? "") ||
      (f.canonicalUrl ?? "") !== (p.canonicalUrl ?? "") ||
      Boolean(f.noIndex) !== Boolean(p.noIndex) ||
      f.status !== p.status ||
      (f.taxGroupId ?? "") !== (p.taxGroupId ?? "") ||
      (f.productTypeId ?? "") !== (p.productTypeId ?? "") ||
      Boolean(f.isDigitalProduct) !== Boolean(p.isDigitalProduct) ||
      (f.viewAlias ?? "") !== (p.viewAlias ?? "") ||
      (f.elementTypeAlias ?? "") !== (p.elementTypeAlias ?? "") ||
      (f.shoppingFeedBrand ?? "") !== (p.shoppingFeedBrand ?? "") ||
      (f.shoppingFeedCondition ?? "") !== (p.shoppingFeedCondition ?? "") ||
      (f.googleShoppingFeedCategory ?? "") !== (p.googleShoppingFeedCategory ?? "") ||
      (f.publishAtUtc ?? "") !== (p.publishAtUtc ?? "") ||
      (f.unpublishAtUtc ?? "") !== (p.unpublishAtUtc ?? "") ||
      Boolean(f.isSubscriptionProduct) !== Boolean(p.isSubscriptionProduct) ||
      (f.subscriptionBillingInterval ?? null) !== (p.subscriptionBillingInterval ?? null) ||
      (f.subscriptionBillingIntervalCount ?? null) !== (p.subscriptionBillingIntervalCount ?? null) ||
      (f.subscriptionTrialDays ?? null) !== (p.subscriptionTrialDays ?? null) ||
      (f.stripePriceId ?? "") !== (p.stripePriceId ?? "") ||
      (f.payPalPlanId ?? "") !== (p.payPalPlanId ?? "") ||
      (f.braintreePlanId ?? "") !== (p.braintreePlanId ?? "") ||
      (f.digitalDeliveryMethod ?? "") !== (p.digitalDeliveryMethod ?? "") ||
      (f.downloadLinkExpiryDays ?? null) !== (p.downloadLinkExpiryDays ?? null) ||
      (f.maxDownloadsPerLink ?? null) !== (p.maxDownloadsPerLink ?? null) ||
      (f.openGraphImage ?? "") !== (p.openGraphImage ?? "");

    if (scalarChanged) return true;

    if (
      JSON.stringify(f.tags ?? []) !== JSON.stringify(p.tags ?? []) ||
      JSON.stringify(f.collectionIds ?? []) !== JSON.stringify(p.collectionIds ?? []) ||
      JSON.stringify(f.warehouseIds ?? []) !== JSON.stringify(p.warehouseIds ?? []) ||
      JSON.stringify(f.rootImages ?? []) !== JSON.stringify(p.rootImages ?? []) ||
      JSON.stringify(f.defaultPackageConfigurations ?? []) !== JSON.stringify(p.defaultPackageConfigurations ?? []) ||
      JSON.stringify(f.digitalFileIds ?? []) !== JSON.stringify(p.digitalFileIds ?? []) ||
      JSON.stringify(f.productOptions ?? []) !== JSON.stringify(p.productOptions ?? []) ||
      JSON.stringify(this._elementPropertyValues ?? {}) !== JSON.stringify(p.elementProperties ?? {})
    ) {
      return true;
    }

    if (this._isSingleVariant() && p.variants[0]) {
      if (JSON.stringify(this._variantFormData) !== JSON.stringify(p.variants[0])) {
        return true;
      }
      if (JSON.stringify(this._assignedFilterIds) !== JSON.stringify(this._originalAssignedFilterIds)) {
        return true;
      }
    }

    if (this._sellingPlansDirty) {
      return true;
    }
    if (this._selectedSellingPlanGroupIds !== null && this._originalSellingPlanGroupIds !== null) {
      if (
        this._selectedSellingPlanGroupIds.length !== this._originalSellingPlanGroupIds.length ||
        this._selectedSellingPlanGroupIds.some((id) => !this._originalSellingPlanGroupIds!.includes(id))
      ) {
        return true;
      }
    }

    return false;
  }

  private async _handleSave(): Promise<void> {
    // Commit any typed-but-unsubmitted tag before validating & saving
    if (this._tagInput.trim()) {
      this._addProductTag();
    }

    if (this._hasInlineFieldErrors()) {
      const msg = localizeTerm(
        this,
        "merchelloProducts_fixInlineVariantErrors",
        "Fix invalid inline variant values before saving.",
      );
      this._errorMessage = msg;
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(this, "merchelloProducts_validationFailed", "Validation failed"),
          message: msg,
        },
      });
      return;
    }

    if (!this._validateForm()) {
      return;
    }

    this._isSaving = true;
    this._errorMessage = null;

    try {
      const isNew = this.#workspaceContext?.isNew ?? true;

      if (isNew) {
        await this._createProduct();
      } else {
        await this._updateProduct();
      }
    } catch (error) {
      this._errorMessage =
        error instanceof Error
          ? error.message
          : localizeTerm(this, "merchelloProducts_unexpectedError", "An unexpected error occurred");
    } finally {
      this._isSaving = false;
    }
  }

  private async _handleDeleteProduct(): Promise<void> {
    if (!this._product?.id || this._isDeleting) return;

    const modalContext = this.#modalManager?.open(this, UMB_CONFIRM_MODAL, {
      data: {
        headline: localizeTerm(this, "merchelloProducts_deleteProductHeadline", "Delete Product"),
        content: localizeTerm(
          this,
          "merchelloProducts_deleteProductConfirmMessage",
          'Delete "%0%" and all of its variants? This action cannot be undone.',
          this._product.rootName,
        ),
        confirmLabel: localizeTerm(this, "merchelloCommon_delete", "Delete"),
        color: "danger",
      },
    });

    try {
      await modalContext?.onSubmit();
    } catch {
      return;
    }
    if (!this.#isConnected || !this._product?.id) return;

    this._isDeleting = true;
    const productName = this._product.rootName;
    const { error } = await MerchelloApi.deleteProduct(this._product.id);
    if (!this.#isConnected) return;
    this._isDeleting = false;

    if (error) {
      this._errorMessage = error.message;
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(this, "merchelloProducts_failedToDeleteProduct", "Failed to delete product"),
          message: error.message,
        },
      });
      return;
    }

    this.#notificationContext?.peek("positive", {
      data: {
        headline: localizeTerm(this, "merchelloProducts_productDeleted", "Product deleted"),
        message: localizeTerm(this, "merchelloProducts_productDeletedMessage", '"%0%" has been deleted.', productName),
      },
    });
    this.#saveShortcut?.allowNextNavigation();
    navigateToProductsList();
  }

  private async _createProduct(): Promise<void> {
    const request: CreateProductRootDto = {
      rootName: this._formData.rootName || "",
      googleShoppingFeedCategory: this._formData.googleShoppingFeedCategory ?? undefined,
      vendor: this._formData.vendor?.trim() || undefined,
      tags: this._formData.tags?.length ? this._formData.tags : undefined,
      shoppingFeedBrand: this._formData.shoppingFeedBrand ?? undefined,
      shoppingFeedCondition: this._formData.shoppingFeedCondition ?? undefined,
      taxGroupId: this._formData.taxGroupId || "",
      productTypeId: this._formData.productTypeId || "",
      collectionIds: this._formData.collectionIds,
      warehouseIds: this._isSimpleMode ? undefined : this._formData.warehouseIds,
      rootImages: this._formData.rootImages,
      isDigitalProduct: this._formData.isDigitalProduct || false,
      digitalDeliveryMethod: this._formData.digitalDeliveryMethod ?? undefined,
      digitalFileIds: this._formData.digitalFileIds ?? undefined,
      downloadLinkExpiryDays: this._formData.downloadLinkExpiryDays ?? undefined,
      maxDownloadsPerLink: this._formData.maxDownloadsPerLink ?? undefined,
      elementTypeAlias: this._formData.elementTypeAlias ?? undefined,
      elementProperties: Object.keys(this._elementPropertyValues).length > 0
        ? this._elementPropertyValues
        : undefined,
      isSubscriptionProduct: this._formData.isSubscriptionProduct ?? false,
      subscriptionBillingInterval: this._formData.isSubscriptionProduct
        ? (this._formData.subscriptionBillingInterval ?? 30)
        : null,
      subscriptionBillingIntervalCount: this._formData.isSubscriptionProduct
        ? Math.max(1, this._formData.subscriptionBillingIntervalCount ?? 1)
        : null,
      subscriptionTrialDays: this._formData.isSubscriptionProduct
        ? (this._formData.subscriptionTrialDays ?? 0)
        : null,
      stripePriceId: this._formData.isSubscriptionProduct
        ? (this._formData.stripePriceId?.trim() || null)
        : null,
      payPalPlanId: this._formData.isSubscriptionProduct
        ? (this._formData.payPalPlanId?.trim() || null)
        : null,
      braintreePlanId: this._formData.isSubscriptionProduct
        ? (this._formData.braintreePlanId?.trim() || null)
        : null,
      defaultVariant: {
        sku: this._variantFormData.sku ?? undefined,
        price: this._variantFormData.price ?? 0,
        costOfGoods: this._variantFormData.costOfGoods ?? 0,
      },
    };

    const { data, error } = await MerchelloApi.createProduct(request);

    if (error) {
      this._errorMessage = error.message;
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(this, "merchelloProducts_failedToCreateProduct", "Failed to create product"),
          message: error.message,
        },
      });
      return;
    }

    if (data) {
      this.#workspaceContext?.updateProduct(data);
      this.#notificationContext?.peek("positive", {
        data: {
          headline: localizeTerm(this, "merchelloProducts_productCreated", "Product created"),
          message: localizeTerm(
            this,
            "merchelloProducts_productCreatedMessage",
            '"%0%" has been created successfully',
            data.rootName,
          ),
        },
      });
      this._validationAttempted = false;
      this._fieldErrors = {};
    }
  }

  private async _updateProduct(): Promise<void> {
    if (!this._product?.id) return;

    const request: UpdateProductRootDto = {
      rootName: this._formData.rootName,
      rootImages: this._formData.rootImages,
      rootUrl: this._formData.rootUrl ?? undefined,
      googleShoppingFeedCategory: this._formData.googleShoppingFeedCategory ?? undefined,
      vendor: this._formData.vendor?.trim() || null,
      clearVendor: !this._formData.vendor?.trim() && Boolean(this._product.vendor),
      tags: this._formData.tags ?? [],
      shoppingFeedBrand: this._formData.shoppingFeedBrand ?? undefined,
      shoppingFeedCondition: this._formData.shoppingFeedCondition ?? undefined,
      isDigitalProduct: this._formData.isDigitalProduct,
      digitalDeliveryMethod: this._formData.digitalDeliveryMethod ?? undefined,
      digitalFileIds: this._formData.digitalFileIds ?? undefined,
      downloadLinkExpiryDays: this._formData.downloadLinkExpiryDays ?? undefined,
      maxDownloadsPerLink: this._formData.maxDownloadsPerLink ?? undefined,
      taxGroupId: this._formData.taxGroupId,
      productTypeId: this._formData.productTypeId,
      collectionIds: this._formData.collectionIds,
      warehouseIds: this._isSimpleMode ? undefined : this._formData.warehouseIds,
      description: this._formData.description ?? undefined,
      metaDescription: this._formData.metaDescription ?? undefined,
      pageTitle: this._formData.pageTitle ?? undefined,
      noIndex: this._formData.noIndex,
      openGraphImage: this._formData.openGraphImage ?? undefined,
      canonicalUrl: this._formData.canonicalUrl ?? undefined,
      defaultPackageConfigurations: this._formData.defaultPackageConfigurations,
      // View alias for front-end rendering
      viewAlias: this._formData.viewAlias,
      // Element Type selection for custom properties
      elementTypeAlias: this._formData.elementTypeAlias ?? "",
      // Element Type property values
      elementProperties: Object.keys(this._elementPropertyValues).length > 0
        ? this._elementPropertyValues
        : undefined,
      // Publishing lifecycle & subscription settings (P5)
      status: this._formData.status,
      publishAtUtc: this._formData.publishAtUtc || null,
      clearPublishAtUtc: !this._formData.publishAtUtc && Boolean(this._product.publishAtUtc),
      unpublishAtUtc: this._formData.unpublishAtUtc || null,
      clearUnpublishAtUtc: !this._formData.unpublishAtUtc && Boolean(this._product.unpublishAtUtc),
      isSubscriptionProduct: this._formData.isSubscriptionProduct ?? false,
      subscriptionBillingInterval: this._formData.isSubscriptionProduct
        ? (this._formData.subscriptionBillingInterval ?? 30)
        : null,
      subscriptionBillingIntervalCount: this._formData.isSubscriptionProduct
        ? Math.max(1, this._formData.subscriptionBillingIntervalCount ?? 1)
        : null,
      subscriptionTrialDays: this._formData.isSubscriptionProduct
        ? (this._formData.subscriptionTrialDays ?? 0)
        : null,
      stripePriceId: this._formData.isSubscriptionProduct
        ? (this._formData.stripePriceId?.trim() ?? "")
        : "",
      payPalPlanId: this._formData.isSubscriptionProduct
        ? (this._formData.payPalPlanId?.trim() ?? "")
        : "",
      braintreePlanId: this._formData.isSubscriptionProduct
        ? (this._formData.braintreePlanId?.trim() ?? "")
        : "",
    };

    const { data, error } = await MerchelloApi.updateProduct(this._product.id, request);

    if (error) {
      this._errorMessage = error.message;
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(this, "merchelloProducts_failedToSaveProduct", "Failed to save product"),
          message: error.message,
        },
      });
      return;
    }

    // For single-variant products, also save variant data; for multi-variant, flush any inline grid edits
    if (this._isSingleVariant() && this._product.variants[0]) {
      const variantError = await this._saveVariantData(this._product.id, this._product.variants[0].id);
      if (variantError) {
        this._errorMessage = variantError.message;
        this.#notificationContext?.peek("danger", {
          data: {
            headline: localizeTerm(this, "merchelloProducts_failedToSaveVariantData", "Failed to save variant data"),
            message: variantError.message,
          },
        });
        return;
      }
    } else if (Object.keys(this._inlineVariantEdits).length > 0) {
      const inlineError = await this._saveInlineVariantEdits(false);
      if (inlineError) {
        this._errorMessage = inlineError;
        return;
      }
    }

    // Save filter assignments if changed (single-variant direct or multi-variant batch delta)
    const filtersSaved = await this._saveFilterAssignments();
    if (!filtersSaved) {
      this._errorMessage = localizeTerm(
        this,
        "merchelloProducts_failedToSaveFilters",
        "Failed to save filters",
      );
      return;
    }

    // Save shipping exclusions (bulk mode - applies to all variants)
    await this._saveShippingExclusions();

    // Save option sort order if changed (sort-only, no variant regeneration)
    await this._saveOptionSortOrderIfChanged();

    // Flush any unsaved Subscribe & Save selling plan group assignments (from any active tab)
    if (
      this._sellingPlansDirty &&
      this._selectedSellingPlanGroupIds !== null &&
      this.#permissions.has(MERCHELLO_PERMISSIONS.catalogWrite)
    ) {
      const { data: spData, error: spError } = await MerchelloApi.saveProductSellingPlans(
        this._product.id,
        this._selectedSellingPlanGroupIds,
      );
      if (spError || !spData) {
        const message =
          spError?.message ??
          localizeTerm(this, "merchelloSubscriptions_unableToSaveProductPlans", "Unable to save selling plans.");
        this._errorMessage = message;
        this.#notificationContext?.peek("danger", {
          data: {
            headline: localizeTerm(this, "merchelloProducts_failedToSaveProduct", "Failed to save product"),
            message,
          },
        });
        return;
      }
      this._originalSellingPlanGroupIds = [...spData.assignedGroupIds];
      this._selectedSellingPlanGroupIds = [...spData.assignedGroupIds];
      this._sellingPlansDirty = false;
    }

    if (data) {
      // Reload to get updated variant data
      await this.#workspaceContext?.reload();
      this.#notificationContext?.peek("positive", {
        data: {
          headline: localizeTerm(this, "merchelloProducts_productSaved", "Product saved"),
          message: localizeTerm(this, "merchelloProducts_changesSavedSuccessfully", "Changes have been saved successfully"),
        },
      });
    }
  }

  private async _saveOptionSortOrderIfChanged(): Promise<void> {
    if (!this._product?.id) return;
    const original = this._product.productOptions ?? [];
    const current = this._formData.productOptions ?? [];
    if (original.length === 0) return;

    const orderChanged = original.some((o, i) => {
      const cur = current[i];
      return !cur || cur.id !== o.id || cur.sortOrder !== o.sortOrder;
    });
    if (!orderChanged) return;

    const options = current.map((opt, index) => ({
      id: opt.id,
      name: opt.name,
      alias: opt.alias ?? undefined,
      sortOrder: index,
      optionTypeAlias: opt.optionTypeAlias ?? undefined,
      optionUiAlias: opt.optionUiAlias ?? undefined,
      isVariant: opt.isVariant,
      isMultiSelect: opt.isVariant ? false : (opt.isMultiSelect ?? true),
      isRequired: opt.isVariant ? false : (opt.isRequired ?? false),
      inputType: opt.isVariant ? 0 : (opt.inputType ?? 0),
      maxLength: opt.isVariant ? null : (opt.maxLength ?? null),
      validationRegex: opt.isVariant ? null : (opt.validationRegex ?? null),
      allowedFileExtensions: opt.isVariant ? null : (opt.allowedFileExtensions ?? null),
      maxFileSizeBytes: opt.isVariant ? null : (opt.maxFileSizeBytes ?? null),
      values: opt.values.map((val, valIndex) => ({
        id: val.id,
        name: val.name,
        sortOrder: valIndex,
        hexValue: val.hexValue ?? undefined,
        mediaKey: val.mediaKey ?? undefined,
        priceAdjustment: val.priceAdjustment,
        costAdjustment: val.costAdjustment,
        skuSuffix: val.skuSuffix ?? undefined,
        weightKg: val.weightKg ?? undefined,
      })),
    }));

    await MerchelloApi.saveProductOptions(this._product.id, options);
  }

  /** Saves shipping exclusions for all variants (bulk mode) */
  private async _saveShippingExclusions(): Promise<void> {
    if (!this._product?.id) return;

    // Get the IDs of options that are excluded
    const excludedIds = this._shippingOptions
      .filter((o) => o.isExcluded)
      .map((o) => o.id);

    // Only call API if there are exclusions or we're clearing existing ones
    const hasExclusions = excludedIds.length > 0;
    const hadExclusions = this._shippingOptions.some((o) => o.isPartiallyExcluded || o.excludedVariantCount > 0);

    if (hasExclusions || hadExclusions) {
      const { error } = await MerchelloApi.updateProductShippingExclusions(this._product.id, excludedIds);
      if (error) {
        this.#notificationContext?.peek("warning", {
          data: {
            headline: localizeTerm(this, "merchelloProducts_shippingExclusionsNotSaved", "Shipping exclusions not saved"),
            message: error.message,
          },
        });
      }
    }
  }

  /**
   * Saves variant data for single-variant products
   */
  private async _saveVariantData(productId: string, variantId: string): Promise<Error | null> {
    const request = {
      sku: this._variantFormData.sku ?? undefined,
      gtin: this._variantFormData.gtin ?? undefined,
      supplierSku: this._variantFormData.supplierSku ?? undefined,
      price: this._variantFormData.price,
      costOfGoods: this._variantFormData.costOfGoods,
      onSale: this._variantFormData.onSale,
      previousPrice: this._variantFormData.previousPrice ?? undefined,
      clearPreviousPrice:
        (this._variantFormData.previousPrice === null || this._variantFormData.previousPrice === undefined) &&
        this._product?.variants[0]?.previousPrice !== null &&
        this._product?.variants[0]?.previousPrice !== undefined,
      saleStartUtc: this._variantFormData.saleStartUtc ?? null,
      clearSaleStartUtc:
        !this._variantFormData.saleStartUtc && Boolean(this._product?.variants[0]?.saleStartUtc),
      saleEndUtc: this._variantFormData.saleEndUtc ?? null,
      clearSaleEndUtc:
        !this._variantFormData.saleEndUtc && Boolean(this._product?.variants[0]?.saleEndUtc),
      availableForPurchase: this._variantFormData.availableForPurchase,
      canPurchase: this._variantFormData.canPurchase,
      url: this._variantFormData.url ?? undefined,
      hsCode: this._variantFormData.hsCode ?? undefined,
      // Shopping feed
      shoppingFeedTitle: this._variantFormData.shoppingFeedTitle ?? undefined,
      shoppingFeedDescription: this._variantFormData.shoppingFeedDescription ?? undefined,
      shoppingFeedColour: this._variantFormData.shoppingFeedColour ?? undefined,
      shoppingFeedMaterial: this._variantFormData.shoppingFeedMaterial ?? undefined,
      shoppingFeedSize: this._variantFormData.shoppingFeedSize ?? undefined,
      shoppingFeedBrand: this._variantFormData.shoppingFeedBrand ?? undefined,
      shoppingFeedCondition: this._variantFormData.shoppingFeedCondition ?? undefined,
      shoppingFeedWidth: this._variantFormData.shoppingFeedWidth ?? undefined,
      shoppingFeedHeight: this._variantFormData.shoppingFeedHeight ?? undefined,
      removeFromFeed: this._variantFormData.removeFromFeed,
      isPreOrder: this._variantFormData.isPreOrder ?? false,
      expectedReleaseDateUtc: this._variantFormData.expectedReleaseDateUtc ?? null,
      clearExpectedReleaseDateUtc:
        !this._variantFormData.expectedReleaseDateUtc && Boolean(this._product?.variants[0]?.expectedReleaseDateUtc),
      // Warehouse stock settings
      warehouseStock: this._variantFormData.warehouseStock?.map((ws) => ({
        warehouseId: ws.warehouseId,
        stock: ws.stock,
        reorderPoint: ws.reorderPoint,
        trackStock: ws.trackStock,
        allowBackorder: ws.allowBackorder ?? false,
        backorderLimit: ws.backorderLimit ?? null,
        clearBackorderLimit: ws.backorderLimit === null,
      })),
    };

    const { error } = await MerchelloApi.updateVariant(productId, variantId, request);
    return error ?? null;
  }

  /**
   * Validates the form and sets field-level errors.
   * Uses validation utility functions for product root and variant validation.
   */
  private _validateForm(): boolean {
    this._validationAttempted = true;
    this._errorMessage = null;

    // Validate product root using utility function
    const productResult = validateProductRoot(this._formData, {
      isDigitalProduct: this._formData.isDigitalProduct,
      skipWarehouseValidation: this._isSimpleMode,
    });
    this._fieldErrors = productResult.errors;

    // Validate variant for single-variant products
    let variantResult = { isValid: true, errors: {} as Record<string, string> };
    if (this._isSingleVariant()) {
      variantResult = validateVariant(this._variantFormData);
    }
    this._variantFieldErrors = variantResult.errors;

    const hasStockErrors = this._isSingleVariant() && !this._formData.isDigitalProduct && this._hasStockValidationErrors();

    // Generate error message if validation failed
    const errorMessage = formatValidationErrorMessage(
      !productResult.isValid,
      !variantResult.isValid
    );
    if (errorMessage) {
      this._errorMessage = errorMessage;
    } else if (hasStockErrors) {
      const firstStockError = Object.values(this._stockValidationErrors)[0];
      this._errorMessage =
        firstStockError ||
        localizeTerm(
          this,
          "merchelloProducts_fixStockValidationErrors",
          "Fix invalid stock settings on the Stock tab before saving.",
        );
    }

    return productResult.isValid && variantResult.isValid && !hasStockErrors;
  }

  /**
   * Checks if there are warnings for variants tab.
   * Uses utility function from variant-helpers.
   */
  private _hasVariantWarnings(): boolean {
    if (!this._product?.variants) return false;
    return hasVariantWarnings(this._product.variants);
  }

  /**
   * Checks if there are warnings for options tab.
   * Uses utility function from variant-helpers.
   */
  private _hasOptionWarnings(): boolean {
    const variantCount = this._product?.variants.length ?? 0;
    const optionCount = this._product?.productOptions.length ?? 0;
    return hasOptionWarnings(variantCount, optionCount);
  }

  private _renderTabs(): unknown {
    const variantCount = this._product?.variants.length ?? 0;
    const optionCount = this._product?.productOptions.length ?? 0;
    const isSingleVariant = this._isSingleVariant();
    const activeTab = this._getActiveTab();
    const detailsHint = this._getTabHint("details");
    const variantsHint = this._getTabHint("variants");
    const optionsHint = this._getTabHint("options");

    const detailsLabel = localizeTerm(this, "merchelloProducts_tabDetails", "Details");
    const basicInfoLabel = localizeTerm(this, "merchelloProducts_tabBasicInfo", "Basic Info");
    const mediaLabel = localizeTerm(this, "merchelloProducts_tabMedia", "Media");
    const shippingLabel = localizeTerm(this, "merchello_shipping", "Shipping");
    const seoLabel = localizeTerm(this, "merchelloProducts_tabSeo", "SEO");
    const shoppingFeedLabel = localizeTerm(this, "merchelloProducts_tabShoppingFeed", "Shopping Feed");
    const stockLabel = localizeTerm(this, "merchelloProducts_stock", "Stock");
    const variantsLabel = localizeTerm(this, "merchelloProducts_columnVariants", "Variants");
    const optionsLabel = localizeTerm(this, "merchelloProducts_tabOptions", "Options");
    const filtersLabel = localizeTerm(this, "merchello_filters", "Filters");

    return html`
      <uui-tab-group slot="header">
        <uui-tab
          label=${detailsLabel}
          href="${this._routerPath}/tab/details"
          ?active=${activeTab === "details"}>
          ${detailsLabel}
          ${detailsHint
            ? html`<uui-badge
                slot="extra"
                class=${detailsHint.color === "warning" ? "tab-warning-badge" : ""}
                color=${detailsHint.color}
                ?attention=${detailsHint.attention ?? false}>!</uui-badge>`
            : nothing}
        </uui-tab>

        ${isSingleVariant
          ? html`
              <uui-tab
                label=${basicInfoLabel}
                href="${this._routerPath}/tab/basic-info"
                ?active=${activeTab === "basic-info"}>
                ${basicInfoLabel}
                ${this._validationAttempted && this._hasBasicInfoErrors() ? html`<uui-badge slot="extra" color="danger" attention>!</uui-badge>` : nothing}
              </uui-tab>
            `
          : nothing}

        <uui-tab
          label=${mediaLabel}
          href="${this._routerPath}/tab/media"
          ?active=${activeTab === "media"}>
          ${mediaLabel}
        </uui-tab>

        ${!this._formData.isDigitalProduct
          ? html`
              <uui-tab
                label=${shippingLabel}
                href="${this._routerPath}/tab/shipping"
                ?active=${activeTab === "shipping"}>
                ${shippingLabel}
              </uui-tab>
            `
          : nothing}

        <uui-tab
          label=${seoLabel}
          href="${this._routerPath}/tab/seo"
          ?active=${activeTab === "seo"}>
          ${seoLabel}
          ${(() => {
            const pendingCount = this._pendingUrlChangeCount ?? this._product?.pendingUrlChangeCount ?? 0;
            return pendingCount > 0
              ? html`<uui-badge slot="extra" class="tab-warning-badge" color="warning">${pendingCount}</uui-badge>`
              : nothing;
          })()}
        </uui-tab>

        <uui-tab
          label=${shoppingFeedLabel}
          href="${this._routerPath}/tab/feed"
          ?active=${activeTab === "feed"}>
          ${shoppingFeedLabel}
        </uui-tab>

        ${isSingleVariant && !this._formData.isDigitalProduct
          ? html`
              <uui-tab
                label=${stockLabel}
                href="${this._routerPath}/tab/stock"
                ?active=${activeTab === "stock"}>
                ${stockLabel}
                ${this._validationAttempted && this._hasStockValidationErrors()
                  ? html`<uui-badge slot="extra" color="danger" attention>!</uui-badge>`
                  : nothing}
              </uui-tab>
            `
          : nothing}

        ${variantCount > 1
          ? html`
              <uui-tab
                label=${variantsLabel}
                href="${this._routerPath}/tab/variants"
                ?active=${activeTab === "variants"}>
                ${localizeTerm(this, "merchelloProducts_tabVariantsCount", "Variants (%0%)", variantCount)}
                ${variantsHint ? html`<uui-badge slot="extra" class="tab-warning-badge" color="warning">!</uui-badge>` : nothing}
              </uui-tab>
            `
          : nothing}

        <uui-tab
          label=${optionsLabel}
          href="${this._routerPath}/tab/options"
          ?active=${activeTab === "options"}>
          ${localizeTerm(this, "merchelloProducts_tabOptionsCount", "Options (%0%)", optionCount)}
          ${optionsHint ? html`<uui-badge slot="extra" class="tab-warning-badge" color="warning">!</uui-badge>` : nothing}
        </uui-tab>

        <uui-tab
          label=${filtersLabel}
          class="merchello-tab--last"
          href="${this._routerPath}/tab/filters"
          ?active=${activeTab === "filters"}>
          ${filtersLabel}
        </uui-tab>

        ${this._renderElementTypeTabs(activeTab)}
      </uui-tab-group>
    `;
  }

  /**
   * Renders the Element Type tabs with visual divider
   */
  private _renderElementTypeTabs(activeTab: string): unknown {
    if (!this._elementType) return nothing;

    const elementTypeTabs = this._getElementTypeTabs();
    const contentLabel = localizeTerm(this, "merchelloProducts_tabContent", "Content");

    return html`
      ${elementTypeTabs.length > 0
        ? elementTypeTabs.map((tab, index) => html`
            <uui-tab
              class=${index === 0 ? "element-type-tab element-type-tab--first" : "element-type-tab"}
              label=${tab.name ?? contentLabel}
              href="${this._routerPath}/tab/content-${tab.id}"
              ?active=${activeTab === `content-${tab.id}`}>
              ${tab.name ?? contentLabel}
            </uui-tab>
          `)
        : html`
            <!-- Single "Content" tab if element type has no tabs defined -->
            <uui-tab
              class="element-type-tab element-type-tab--first"
              label=${contentLabel}
              href="${this._routerPath}/tab/content"
              ?active=${activeTab === "content"}>
              ${contentLabel}
            </uui-tab>
          `
      }
    `;
  }

  /**
   * Renders the content tab with Element Type properties
   */
  private _renderContentTab(activeTab: string): unknown {
    if (!this._elementType) return nothing;

    const tabId = this._getContentTabId(activeTab);

    return html`
      <div class="tab-content">
        <merchello-product-element-properties
          .elementType=${this._elementType}
          .values=${this._elementPropertyValues}
          .activeTabId=${tabId}
          @values-change=${this._onElementPropertiesChange}>
        </merchello-product-element-properties>
      </div>
    `;
  }

  /**
   * Handles property value changes from the element properties component
   */
  private _onElementPropertiesChange(e: CustomEvent<ElementPropertiesChangeDetail>): void {
    const { values } = e.detail;
    const merged = { ...this._elementPropertyValues, ...values };
    this._elementPropertyValues = merged;
    this.#workspaceContext?.setElementPropertyValues(merged);
  }

  private _renderDetailsTab(): unknown {
    const isNew = this.#workspaceContext?.isNew ?? true;
    const canWriteCatalog = this.#permissions.has(MERCHELLO_PERMISSIONS.catalogWrite);
    const productViewLabel = localizeTerm(this, "merchelloProducts_productView", "Product View");

    return html`
      <div class="tab-content">
        ${isNew
          ? html`
              <uui-box class="info-banner">
                <div class="info-content">
                  <uui-icon name="icon-info"></uui-icon>
                  <div>
                    <strong>${localizeTerm(this, "merchelloProducts_gettingStarted", "Getting Started")}</strong>
                    <p>
                      ${localizeTerm(
                        this,
                        "merchelloProducts_gettingStartedDescription",
                        "Fill in the basic product information below. You can add variants and options after creating the product.",
                      )}
                    </p>
                  </div>
                </div>
              </uui-box>
            `
          : nothing}

        <uui-box headline=${localizeTerm(this, "merchelloProducts_basicInformation", "Basic Information")}>
          <umb-property-dataset
            .value=${this._getDetailsDatasetValue()}
            @change=${this._handleDetailsDatasetChange}>
            <umb-property
              alias="rootName"
              label=${localizeTerm(this, "merchelloProducts_productName", "Product Name")}
              description=${localizeTerm(
                this,
                "merchelloProducts_customerFacingProductName",
                "Customer-facing product name",
              )}
              property-editor-ui-alias="Umb.PropertyEditorUi.TextBox"
              .validation=${{ mandatory: true }}>
            </umb-property>

            <umb-property
              alias="taxGroupId"
              label=${localizeTerm(this, "merchelloProducts_taxGroup", "Tax Group")}
              description=${localizeTerm(
                this,
                "merchelloProducts_taxRateAppliedDescription",
                "Tax rate applied to this product",
              )}
              property-editor-ui-alias="Umb.PropertyEditorUi.Dropdown"
              .config=${this._getTaxGroupPropertyConfig()}
              .validation=${{ mandatory: true }}>
            </umb-property>

            <umb-property-layout
              alias="viewAlias"
              label=${productViewLabel}
              description=${localizeTerm(
                this,
                "merchelloProducts_productViewDescription",
                "Select the view template used to render this product on the front-end",
              )}>
              <div slot="editor" class="view-select-editor">
                <uui-select
                  label=${productViewLabel}
                  .options=${this._getViewOptions()}
                  ?disabled=${!canWriteCatalog}
                  @change=${this._handleViewAliasChange}>
                </uui-select>
                ${this._productViews.length === 0
                  ? html`<p class="hint">
                      ${localizeTerm(
                        this,
                        "merchelloProducts_noProductViewsHint",
                        "No product views found. Add .cshtml files to ~/Views/Products/.",
                      )}
                    </p>`
                  : nothing}
              </div>
            </umb-property-layout>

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
                "merchelloProducts_digitalProductDetailDescription",
                "No shipping costs, instant delivery, no warehouse needed",
              )}
              property-editor-ui-alias="Umb.PropertyEditorUi.Toggle">
            </umb-property>

            <umb-property
              alias="description"
              label=${localizeTerm(this, "merchelloCommon_description", "Description")}
              description=${localizeTerm(
                this,
                "merchelloProducts_descriptionEditorHint",
                "Product description for your storefront. Edit the DataType in Settings > Data Types to customise the editor toolbar.",
              )}
              property-editor-ui-alias="Umb.PropertyEditorUi.Tiptap"
              .config=${this._descriptionEditorConfig}>
            </umb-property>
          </umb-property-dataset>
        </uui-box>

        <uui-box headline=${localizeTerm(this, "merchelloProducts_categorisation", "Categorisation")}>
          <umb-property-dataset
            .value=${this._getCategorisationDatasetValue()}
            @change=${this._handleCategorisationDatasetChange}>
            <umb-property
              alias="productTypeId"
              label=${localizeTerm(this, "merchelloProducts_productType", "Product Type")}
              description=${localizeTerm(
                this,
                "merchelloProducts_productTypeDetailDescription",
                "Categorise your product for reporting and organisation",
              )}
              property-editor-ui-alias="Umb.PropertyEditorUi.Dropdown"
              .config=${this._getProductTypePropertyConfig()}
              .validation=${{ mandatory: true }}>
            </umb-property>

            <umb-property
              alias="collectionIds"
              label=${localizeTerm(this, "merchello_collections", "Collections")}
              description=${localizeTerm(
                this,
                "merchelloProducts_collectionsDescription",
                "Assign this product to one or more collections for storefront organisation",
              )}
              property-editor-ui-alias="Merchello.PropertyEditorUi.CollectionPicker"
              .config=${this._collectionPickerConfig}>
            </umb-property>

            <umb-property
              alias="googleShoppingFeedCategory"
              label=${localizeTerm(this, "merchelloProducts_shoppingCategory", "Shopping Category")}
              description=${localizeTerm(
                this,
                "merchelloProducts_shoppingCategoryDescription",
                "Select a shopping taxonomy category for this product",
              )}
              property-editor-ui-alias="Merchello.PropertyEditorUi.GoogleShoppingCategoryPicker">
            </umb-property>
          </umb-property-dataset>

          <umb-property-layout
            label=${localizeTerm(this, "merchelloProducts_vendor", "Vendor")}
            description=${localizeTerm(
              this,
              "merchelloProducts_vendorDescription",
              "Manufacturer, brand, or supplier used for filtering and reporting.",
            )}>
            <div slot="editor">
              <input
                id="product-vendor-input"
                type="text"
                class="native-text-input"
                aria-label=${localizeTerm(this, "merchelloProducts_vendor", "Vendor")}
                list="product-detail-vendors-list"
                maxlength="200"
                ?disabled=${!this.#permissions.has(MERCHELLO_PERMISSIONS.catalogWrite)}
                .value=${this._formData.vendor ?? ""}
                placeholder=${localizeTerm(this, "merchelloProducts_vendorPlaceholder", "e.g., Acme Goods")}
                @input=${(e: Event) => {
                  const val = (e.target as HTMLInputElement).value;
                  this._formData = { ...this._formData, vendor: val || null };
                }} />
              <datalist id="product-detail-vendors-list">
                ${this._knownVendors.map((v) => html`<option value=${v}></option>`)}
              </datalist>
            </div>
          </umb-property-layout>

          <umb-property-layout
            label=${localizeTerm(this, "merchelloProducts_tags", "Tags")}
            description=${localizeTerm(
              this,
              "merchelloProducts_tagsDescription",
              "Add searchable tags to organise products and power filtering.",
            )}>
            <div slot="editor" class="tags-editor">
              ${this.#permissions.has(MERCHELLO_PERMISSIONS.catalogWrite)
                ? html`
                    <div class="tags-input-row">
                      <input
                        id="product-tags-input"
                        type="text"
                        class="native-text-input"
                        maxlength="100"
                        aria-label=${localizeTerm(this, "merchelloProducts_tags", "Tags")}
                        list="product-detail-tags-list"
                        .value=${this._tagInput}
                        placeholder=${localizeTerm(this, "merchelloProducts_tagInputPlaceholder", "Type a tag and press Enter")}
                        @input=${(e: Event) => {
                          this._tagInput = (e.target as HTMLInputElement).value;
                          this._tagFeedback = null;
                        }}
                        @keydown=${(e: KeyboardEvent) => {
                          if (e.key === "Enter" || e.key === ",") {
                            e.preventDefault();
                            this._addProductTag();
                          } else if (e.key === "Backspace" && this._tagInput === "") {
                            const tags = this._formData.tags ?? [];
                            if (tags.length > 0) {
                              this._formData = { ...this._formData, tags: tags.slice(0, -1) };
                            }
                          }
                        }} />
                      <datalist id="product-detail-tags-list">
                        ${this._knownTags.map((t) => html`<option value=${t.name}></option>`)}
                      </datalist>
                      <uui-button
                        look="secondary"
                        compact
                        label=${localizeTerm(this, "merchelloCommon_add", "Add")}
                        @click=${this._addProductTag}>
                        ${localizeTerm(this, "merchelloCommon_add", "Add")}
                      </uui-button>
                    </div>
                    ${this._tagFeedback
                      ? html`<span class="tag-feedback" role="status">${this._tagFeedback}</span>`
                      : nothing}
                  `
                : nothing}
              ${(this._formData.tags ?? []).length > 0
                ? html`
                    <div class="tags-chip-list">
                      ${(this._formData.tags ?? []).map(
                        (tag) => html`
                          <span class="product-tag-chip">
                            ${tag}
                            ${this.#permissions.has(MERCHELLO_PERMISSIONS.catalogWrite)
                              ? html`
                                  <button
                                    type="button"
                                    aria-label=${localizeTerm(this, "merchelloCommon_remove", "Remove")}
                                    @click=${() => this._removeProductTag(tag)}>
                                    ×
                                  </button>
                                `
                              : nothing}
                          </span>
                        `,
                      )}
                    </div>
                  `
                : !this.#permissions.has(MERCHELLO_PERMISSIONS.catalogWrite)
                  ? html`<span class="readonly-empty">—</span>`
                  : nothing}
            </div>
          </umb-property-layout>
        </uui-box>

        ${this._formData.isDigitalProduct
          ? html`
              <uui-box headline=${localizeTerm(this, "merchelloProducts_digitalDelivery", "Digital Delivery")}>
                <umb-property-dataset
                  .value=${this._getDigitalDeliveryDatasetValue()}
                  @change=${this._handleDigitalDeliveryDatasetChange}>
                  <umb-property
                    alias="digitalDeliveryMethod"
                    label=${localizeTerm(this, "merchelloProducts_deliveryMethod", "Delivery Method")}
                    description=${localizeTerm(
                      this,
                      "merchelloProducts_deliveryMethodDescription",
                      "Choose how customers receive their digital files after payment.",
                    )}
                    property-editor-ui-alias="Umb.PropertyEditorUi.Dropdown"
                    .config=${this._getDigitalDeliveryMethodConfig()}>
                  </umb-property>

                  <umb-property
                    alias="digitalFileIds"
                    label=${localizeTerm(this, "merchelloProducts_downloadableFiles", "Downloadable Files")}
                    description=${localizeTerm(
                      this,
                      "merchelloProducts_downloadableFilesDescription",
                      "Select one or more files from the Umbraco Media Library to deliver on purchase.",
                    )}
                    property-editor-ui-alias="Umb.PropertyEditorUi.MediaPicker"
                    .config=${[{ alias: "multiple", value: true }]}>
                  </umb-property>

                  <umb-property
                    alias="downloadLinkExpiryDays"
                    label=${localizeTerm(this, "merchelloProducts_downloadLinkExpiryDays", "Download Link Expiry (Days)")}
                    description=${localizeTerm(
                      this,
                      "merchelloProducts_downloadLinkExpiryDaysDescription",
                      "Number of days before download links expire. Set to 0 for links that never expire.",
                    )}
                    property-editor-ui-alias="Umb.PropertyEditorUi.Integer"
                    .config=${[{ alias: "min", value: 0 }]}>
                  </umb-property>

                  <umb-property
                    alias="maxDownloadsPerLink"
                    label=${localizeTerm(this, "merchelloProducts_maxDownloadsPerLink", "Max Downloads Per Link")}
                    description=${localizeTerm(
                      this,
                      "merchelloProducts_maxDownloadsPerLinkDescription",
                      "Maximum number of times each link can be downloaded. Set to 0 for unlimited.",
                    )}
                    property-editor-ui-alias="Umb.PropertyEditorUi.Integer"
                    .config=${[{ alias: "min", value: 0 }]}>
                  </umb-property>
                </umb-property-dataset>
              </uui-box>
            `
          : nothing}

        ${!this._isSimpleMode && !this._formData.isDigitalProduct
          ? html`
              <uui-box headline=${localizeTerm(this, "merchello_warehouses", "Warehouses")}>
                <umb-property-layout
                  label=${localizeTerm(this, "merchelloProducts_stockLocations", "Stock Locations")}
                  description=${localizeTerm(
                    this,
                    "merchelloProducts_selectWarehousesDescription",
                    "Select which warehouses stock this product",
                  )}
                  mandatory
                  ?invalid=${!!this._fieldErrors.warehouseIds}>
                  <div slot="editor">
                    ${this._renderWarehouseSelector()}
                  </div>
                  ${this._fieldErrors.warehouseIds
                    ? html`<span class="field-error-message">${this._fieldErrors.warehouseIds}</span>`
                    : nothing}
                </umb-property-layout>
                ${this._renderWarehouseSetupWarning()}
              </uui-box>
            `
          : nothing}

        <uui-box headline=${localizeTerm(this, "merchelloProducts_publishingLifecycleHeadline", "Publishing Lifecycle & Schedule")}>
          <div class="lifecycle-grid">
            <uui-form-layout-item>
              <uui-label slot="label">
                ${localizeTerm(this, "merchelloProducts_publishingStatus", "Publishing Status")}
              </uui-label>
              <select
                class="native-select"
                aria-label=${localizeTerm(this, "merchelloProducts_publishingStatus", "Publishing Status")}
                ?disabled=${!canWriteCatalog}
                .value=${String(this._formData.status ?? 10)}
                @change=${(e: Event) => {
                  const nextStatus = Number((e.target as HTMLSelectElement).value) as 0 | 10 | 20;
                  this._formData = { ...this._formData, status: nextStatus };
                }}
              >
                <option value="0">
                  ${localizeTerm(
                    this,
                    "merchelloProducts_statusDraftOption",
                    "Draft (Hidden from storefront & checkout)",
                  )}
                </option>
                <option value="10">
                  ${localizeTerm(this, "merchelloProducts_statusActiveOption", "Active (Live on storefront)")}
                </option>
                <option value="20">
                  ${localizeTerm(this, "merchelloProducts_statusArchivedOption", "Archived (Retired from catalogue)")}
                </option>
              </select>
            </uui-form-layout-item>
            <uui-form-layout-item>
              <uui-label slot="label">
                ${localizeTerm(this, "merchelloProducts_scheduledPublish", "Scheduled Publish")}
              </uui-label>
              <span slot="description">
                ${localizeTerm(
                  this,
                  "merchelloProducts_scheduledPublishLocalDescription",
                  "Local browser time (saved in UTC). Leave blank to publish immediately when Active.",
                )}
              </span>
              <div class="schedule-date-row">
                <uui-input
                  type="datetime-local"
                  label=${localizeTerm(this, "merchelloProducts_scheduledPublish", "Scheduled Publish")}
                  ?disabled=${!canWriteCatalog}
                  .value=${this._formatDateTimeLocal(this._formData.publishAtUtc)}
                  @change=${(e: Event) =>
                    this._handleScheduleDateChange("publishAtUtc", (e.target as HTMLInputElement).value)}
                ></uui-input>
                ${this._formData.publishAtUtc && canWriteCatalog
                  ? html`
                      <uui-button
                        compact
                        look="secondary"
                        label=${localizeTerm(this, "merchelloCommon_clear", "Clear")}
                        @click=${() => this._handleScheduleDateChange("publishAtUtc", "")}
                      >
                        ${localizeTerm(this, "merchelloCommon_clear", "Clear")}
                      </uui-button>
                    `
                  : nothing}
              </div>
            </uui-form-layout-item>
            <uui-form-layout-item>
              <uui-label slot="label">
                ${localizeTerm(this, "merchelloProducts_scheduledUnpublish", "Scheduled Unpublish")}
              </uui-label>
              <span slot="description">
                ${localizeTerm(
                  this,
                  "merchelloProducts_scheduledUnpublishLocalDescription",
                  "Local browser time (saved in UTC). Must be after Scheduled Publish when both are set.",
                )}
              </span>
              <div class="schedule-date-row">
                <uui-input
                  type="datetime-local"
                  label=${localizeTerm(this, "merchelloProducts_scheduledUnpublish", "Scheduled Unpublish")}
                  ?disabled=${!canWriteCatalog}
                  ?error=${Boolean(this._fieldErrors.unpublishAtUtc)}
                  error-message=${this._fieldErrors.unpublishAtUtc ?? ""}
                  .value=${this._formatDateTimeLocal(this._formData.unpublishAtUtc)}
                  @change=${(e: Event) =>
                    this._handleScheduleDateChange("unpublishAtUtc", (e.target as HTMLInputElement).value)}
                ></uui-input>
                ${this._formData.unpublishAtUtc && canWriteCatalog
                  ? html`
                      <uui-button
                        compact
                        look="secondary"
                        label=${localizeTerm(this, "merchelloCommon_clear", "Clear")}
                        @click=${() => this._handleScheduleDateChange("unpublishAtUtc", "")}
                      >
                        ${localizeTerm(this, "merchelloCommon_clear", "Clear")}
                      </uui-button>
                    `
                  : nothing}
              </div>
              ${this._fieldErrors.unpublishAtUtc
                ? html`<span class="field-error-message" role="alert">${this._fieldErrors.unpublishAtUtc}</span>`
                : nothing}
            </uui-form-layout-item>
          </div>
        </uui-box>

        <uui-box headline=${localizeTerm(this, "merchelloProducts_recurringSubscriptionBilling", "Recurring Subscription Billing")}>
          <div class="subscription-callout">
            <uui-icon name="icon-info"></uui-icon>
            <span>
              ${localizeTerm(
                this,
                "merchelloProducts_recurringVsSellingPlansHelp",
                "Use Recurring Subscription Billing for subscription-only memberships billed on a single fixed cycle. To offer optional Subscribe & Save frequencies and discounts alongside one-time purchases, use Subscribe & Save Selling Plans below.",
              )}
            </span>
          </div>
          <uui-toggle
            label=${localizeTerm(
              this,
              "merchelloProducts_sellAsSubscriptionToggle",
              "Sell as a recurring subscription product",
            )}
            ?disabled=${!canWriteCatalog}
            .checked=${Boolean(this._formData.isSubscriptionProduct)}
            @change=${(e: Event) => {
              this._formData = {
                ...this._formData,
                isSubscriptionProduct: (e.target as HTMLInputElement).checked,
              };
            }}
          ></uui-toggle>
          ${this._formData.isSubscriptionProduct
            ? html`
                <div class="lifecycle-grid">
                  <uui-form-layout-item>
                    <uui-label slot="label">
                      ${localizeTerm(this, "merchelloProducts_billingInterval", "Billing Interval")}
                    </uui-label>
                    <uui-select
                      label=${localizeTerm(this, "merchelloProducts_billingInterval", "Billing Interval")}
                      ?disabled=${!canWriteCatalog}
                      .options=${[
                        {
                          name: localizeTerm(this, "merchelloProducts_intervalDaily", "Daily"),
                          value: "1",
                          selected: (this._formData.subscriptionBillingInterval ?? 30) === 1,
                        },
                        {
                          name: localizeTerm(this, "merchelloProducts_intervalWeekly", "Weekly"),
                          value: "7",
                          selected: (this._formData.subscriptionBillingInterval ?? 30) === 7,
                        },
                        {
                          name: localizeTerm(this, "merchelloProducts_intervalMonthly", "Monthly"),
                          value: "30",
                          selected: (this._formData.subscriptionBillingInterval ?? 30) === 30,
                        },
                        {
                          name: localizeTerm(this, "merchelloProducts_intervalYearly", "Yearly"),
                          value: "365",
                          selected: (this._formData.subscriptionBillingInterval ?? 30) === 365,
                        },
                      ]}
                      @change=${(e: Event) => {
                        const val = Number((e.target as HTMLSelectElement).value) as 1 | 7 | 30 | 365;
                        this._formData = { ...this._formData, subscriptionBillingInterval: val };
                      }}
                    ></uui-select>
                  </uui-form-layout-item>
                  <uui-form-layout-item>
                    <uui-label slot="label">
                      ${localizeTerm(this, "merchelloProducts_intervalCount", "Interval Count")}
                    </uui-label>
                    <uui-input
                      type="number"
                      min="1"
                      label=${localizeTerm(this, "merchelloProducts_intervalCount", "Interval Count")}
                      ?disabled=${!canWriteCatalog}
                      .value=${String(this._formData.subscriptionBillingIntervalCount ?? 1)}
                      @input=${(e: Event) => {
                        this._formData = {
                          ...this._formData,
                          subscriptionBillingIntervalCount: Math.max(1, Number((e.target as HTMLInputElement).value) || 1),
                        };
                      }}
                    ></uui-input>
                  </uui-form-layout-item>
                  <uui-form-layout-item>
                    <uui-label slot="label">
                      ${localizeTerm(this, "merchelloProducts_freeTrialDays", "Free Trial Days")}
                    </uui-label>
                    <uui-input
                      type="number"
                      min="0"
                      label=${localizeTerm(this, "merchelloProducts_freeTrialDays", "Free Trial Days")}
                      ?disabled=${!canWriteCatalog}
                      .value=${String(this._formData.subscriptionTrialDays ?? 0)}
                      @input=${(e: Event) => {
                        this._formData = {
                          ...this._formData,
                          subscriptionTrialDays: Math.max(0, Number((e.target as HTMLInputElement).value) || 0),
                        };
                      }}
                    ></uui-input>
                  </uui-form-layout-item>
                </div>
                <details class="advanced-disclosure">
                  <summary>
                    ${localizeTerm(
                      this,
                      "merchelloProducts_advancedPaymentGatewayOverrides",
                      "Advanced: Payment Gateway Overrides",
                    )}
                  </summary>
                  <div class="lifecycle-grid advanced-disclosure-body">
                    <uui-form-layout-item>
                      <uui-label slot="label">
                        ${localizeTerm(this, "merchelloProducts_stripePriceId", "Stripe Price ID (optional)")}
                      </uui-label>
                      <span slot="description">
                        ${localizeTerm(this, "merchelloProducts_stripePriceIdDesc", "Leave blank to auto-create Stripe recurring pricing.")}
                      </span>
                      <uui-input
                        label=${localizeTerm(this, "merchelloProducts_stripePriceId", "Stripe Price ID (optional)")}
                        placeholder="price_..."
                        ?disabled=${!canWriteCatalog}
                        .value=${this._formData.stripePriceId ?? ""}
                        @input=${(e: Event) => {
                          this._formData = {
                            ...this._formData,
                            stripePriceId: (e.target as HTMLInputElement).value,
                          };
                        }}
                      ></uui-input>
                    </uui-form-layout-item>
                    <uui-form-layout-item>
                      <uui-label slot="label">
                        ${localizeTerm(this, "merchelloProducts_payPalPlanId", "PayPal Plan ID (optional)")}
                      </uui-label>
                      <span slot="description">
                        ${localizeTerm(this, "merchelloProducts_payPalPlanIdDesc", "Leave blank to auto-create a PayPal Billing Plan.")}
                      </span>
                      <uui-input
                        label=${localizeTerm(this, "merchelloProducts_payPalPlanId", "PayPal Plan ID (optional)")}
                        placeholder="P-..."
                        ?disabled=${!canWriteCatalog}
                        .value=${this._formData.payPalPlanId ?? ""}
                        @input=${(e: Event) => {
                          this._formData = {
                            ...this._formData,
                            payPalPlanId: (e.target as HTMLInputElement).value,
                          };
                        }}
                      ></uui-input>
                    </uui-form-layout-item>
                    <uui-form-layout-item>
                      <uui-label slot="label">
                        ${localizeTerm(this, "merchelloProducts_braintreePlanId", "Braintree Plan ID")}
                      </uui-label>
                      <span slot="description">
                        ${localizeTerm(this, "merchelloProducts_braintreePlanIdDesc", "Required when accepting recurring subscriptions via Braintree.")}
                      </span>
                      <uui-input
                        label=${localizeTerm(this, "merchelloProducts_braintreePlanId", "Braintree Plan ID")}
                        placeholder="monthly_plan"
                        ?disabled=${!canWriteCatalog}
                        .value=${this._formData.braintreePlanId ?? ""}
                        @input=${(e: Event) => {
                          this._formData = {
                            ...this._formData,
                            braintreePlanId: (e.target as HTMLInputElement).value,
                          };
                        }}
                      ></uui-input>
                    </uui-form-layout-item>
                  </div>
                </details>
              `
            : nothing}
        </uui-box>

        ${this._product?.id
          ? html`<merchello-product-selling-plans-panel
              .productRootId=${this._product.id}
              .selectedGroupIds=${this._selectedSellingPlanGroupIds ?? undefined}
              @selling-plans-loaded=${(e: CustomEvent<SellingPlansLoadedDetail>) => {
                this._originalSellingPlanGroupIds = [...e.detail.assignedGroupIds];
                if (this._selectedSellingPlanGroupIds === null) {
                  this._selectedSellingPlanGroupIds = [...e.detail.assignedGroupIds];
                }
              }}
              @selling-plans-saved=${(e: CustomEvent<SellingPlansLoadedDetail>) => {
                this._originalSellingPlanGroupIds = [...e.detail.assignedGroupIds];
                this._selectedSellingPlanGroupIds = [...e.detail.assignedGroupIds];
                this._sellingPlansDirty = false;
              }}
              @selling-plans-change=${(e: CustomEvent<SellingPlansChangeDetail>) => {
                this._selectedSellingPlanGroupIds = [...e.detail.selectedGroupIds];
                this._sellingPlansDirty = e.detail.isDirty;
              }}
            ></merchello-product-selling-plans-panel>`
          : nothing}

        ${this._product?.id
          ? html`
              <merchello-product-translations-panel
                productRootId=${this._product.id}
                .productOptions=${this._formData.productOptions}
                ?canWrite=${this.#permissions.has(MERCHELLO_PERMISSIONS.catalogWrite)}
                @translation-saved=${() => void this._handleTranslationSaved()}
              ></merchello-product-translations-panel>

              <merchello-product-stores-panel
                productRootId=${this._product.id}
                ?canWrite=${this.#permissions.has(MERCHELLO_PERMISSIONS.catalogWrite)}
              ></merchello-product-stores-panel>

              ${this._product.variants?.[0]?.id
                ? html`
                    <merchello-product-bundle-panel
                      productId=${(this._product.variants.find((v) => v.default) ?? this._product.variants[0]).id}
                      .variants=${this._product.variants}
                      ?canWrite=${this.#permissions.has(MERCHELLO_PERMISSIONS.catalogWrite)}
                    ></merchello-product-bundle-panel>
                  `
                : nothing}
            `
          : nothing}
      </div>
    `;
  }

  private _renderWarehouseSelector(): unknown {
    const selectedWarehouseIds = this._formData.warehouseIds ?? [];

    return html`
      <merchello-product-warehouse-selector
        .warehouses=${this._warehouses}
        .selectedWarehouseIds=${selectedWarehouseIds}
        .showConfigureLinks=${true}
        @warehouse-selection-change=${this._handleWarehouseSelectionChange}>
      </merchello-product-warehouse-selector>
    `;
  }

  private _renderWarehouseSetupWarning(): unknown {
    const summary = this._getSelectedWarehouseSetupSummary();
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
              "merchelloProducts_warehouseSetupSaveWarningHint",
              "Saving is still allowed, but shipping availability may be incomplete.",
            )}
          </p>
        </div>
      </div>
    `;
  }

  private _renderMediaTab(): unknown {
    return html`
      <div class="tab-content">
        <uui-box headline=${localizeTerm(this, "merchelloProducts_productImages", "Product Images")}>
          <umb-property-dataset
            .value=${this._getMediaDatasetValue()}
            @change=${this._handleMediaDatasetChange}>
            <umb-property
              alias="rootImages"
              label=${localizeTerm(this, "merchelloProducts_images", "Images")}
              description=${localizeTerm(
                this,
                "merchelloProducts_rootImagesDescription",
                "Add images that will be displayed on your storefront. These images are shared across all variants.",
              )}
              property-editor-ui-alias="Umb.PropertyEditorUi.MediaPicker"
              .config=${[{ alias: "multiple", value: true }]}>
            </umb-property>
          </umb-property-dataset>
        </uui-box>
      </div>
    `;
  }

  // ============================================
  // Shipping Tab
  // ============================================

  /**
   * Renders the shipping tab with package configurations.
   * Uses the shared product-packages component.
   */
  private _renderShippingTab(): unknown {
    const packages = this._formData.defaultPackageConfigurations ?? [];
    const isNew = this.#workspaceContext?.isNew ?? true;

    return html`
      <div class="tab-content">
        <uui-box class="info-banner">
          <div class="info-content">
            <uui-icon name="icon-info"></uui-icon>
            <div>
              <strong>
                ${localizeTerm(this, "merchelloProducts_defaultShippingPackages", "Default Shipping Packages")}
              </strong>
              <p>
                ${localizeTerm(
                  this,
                  "merchelloProducts_defaultShippingPackagesDescription",
                  "Define the default package configurations for this product. These are used for shipping rate calculations and can be overridden at the variant level.",
                )}
              </p>
            </div>
          </div>
        </uui-box>

        <uui-box headline=${localizeTerm(this, "merchelloProducts_packageConfigurations", "Package Configurations")}>
          <merchello-product-packages
            .packages=${packages}
            .editable=${true}
            .disableAdd=${isNew}
            @packages-change=${this._handlePackagesChange}>
          </merchello-product-packages>
        </uui-box>

        <merchello-product-shipping-exclusions
          .shippingOptions=${this._shippingOptions}
          .variantMode=${false}
          .isNewProduct=${isNew}
          @shipping-exclusions-change=${this._handleShippingExclusionsChange}>
        </merchello-product-shipping-exclusions>
      </div>
    `;
  }

  /** Handles packages change from the shared component */
  private _handlePackagesChange(e: CustomEvent<PackagesChangeDetail>): void {
    this._formData = { ...this._formData, defaultPackageConfigurations: e.detail.packages };
  }

  /** Handles shipping exclusions change from the shared component */
  private _handleShippingExclusionsChange(e: CustomEvent<ShippingExclusionsChangeDetail>): void {
    // Update the local state - when checked=true, the option IS excluded
    this._shippingOptions = this._shippingOptions.map((o) => ({
      ...o,
      isExcluded: e.detail.excludedShippingOptionIds.includes(o.id),
      isPartiallyExcluded: false, // When bulk editing, clear partial state
    }));
  }

  private _renderSeoTab(): unknown {
    return html`
      <div class="tab-content">
        <uui-box headline=${localizeTerm(this, "merchelloProducts_seoHeadline", "Search Engine Optimisation")}>
          <umb-property-dataset
            .value=${this._getSeoDatasetValue()}
            @change=${this._handleSeoDatasetChange}>
            <umb-property
              alias="rootUrl"
              label=${localizeTerm(this, "merchelloProducts_productUrl", "Product URL")}
              description=${localizeTerm(
                this,
                "merchelloProducts_productUrlDescription",
                "The URL path for this product on your storefront",
              )}
              property-editor-ui-alias="Umb.PropertyEditorUi.TextBox"
              .config=${[{ alias: "maxChars", value: 1000 }]}>
            </umb-property>

            <umb-property
              alias="pageTitle"
              label=${localizeTerm(this, "merchelloProducts_pageTitle", "Page Title")}
              description=${localizeTerm(
                this,
                "merchelloProducts_pageTitleDescription",
                "The title shown in browser tabs and search results (recommended: under 60 characters)",
              )}
              property-editor-ui-alias="Umb.PropertyEditorUi.TextBox"
              .config=${[{ alias: "maxChars", value: 100 }]}>
            </umb-property>

            <umb-property
              alias="metaDescription"
              label=${localizeTerm(this, "merchelloProducts_metaDescription", "Meta Description")}
              description=${localizeTerm(
                this,
                "merchelloProducts_metaDescriptionDescription",
                "The description shown in search results (recommended: 150-160 characters)",
              )}
              property-editor-ui-alias="Umb.PropertyEditorUi.TextArea"
              .config=${[{ alias: "maxChars", value: 200 }]}>
            </umb-property>

            <umb-property
              alias="canonicalUrl"
              label=${localizeTerm(this, "merchelloProducts_canonicalUrl", "Canonical URL")}
              description=${localizeTerm(
                this,
                "merchelloProducts_canonicalUrlDescription",
                "Optional URL to indicate the preferred version of this page for SEO",
              )}
              property-editor-ui-alias="Umb.PropertyEditorUi.TextBox"
              .config=${[{ alias: "maxChars", value: 1000 }]}>
            </umb-property>

            <umb-property
              alias="noIndex"
              label=${localizeTerm(this, "merchelloProducts_hideFromSearchEngines", "Hide from Search Engines")}
              description=${localizeTerm(
                this,
                "merchelloProducts_hideFromSearchEnginesDescription",
                "Adds noindex meta tag to prevent search engines from indexing this page",
              )}
              property-editor-ui-alias="Umb.PropertyEditorUi.Toggle">
            </umb-property>
          </umb-property-dataset>
        </uui-box>

        <uui-box headline=${localizeTerm(this, "merchelloProducts_socialSharing", "Social Sharing")}>
          <umb-property-dataset
            .value=${this._getSocialDatasetValue()}
            @change=${this._handleSocialDatasetChange}>
            <umb-property
              alias="openGraphImage"
              label=${localizeTerm(this, "merchelloProducts_openGraphImage", "Open Graph Image")}
              description=${localizeTerm(
                this,
                "merchelloProducts_openGraphImageDescription",
                "Image displayed when this page is shared on social media",
              )}
              property-editor-ui-alias="Umb.PropertyEditorUi.MediaPicker"
              .config=${[{ alias: "multiple", value: false }]}>
            </umb-property>
          </umb-property-dataset>
          <small class="hint">
            ${localizeTerm(this, "merchelloProducts_openGraphImageHint", "Recommended size: 1200x630 pixels")}
          </small>
        </uui-box>

        <uui-box headline=${localizeTerm(this, "merchelloProducts_searchPreview", "Search Preview")}>
          <div>${this._renderGoogleSearchPreview()}</div>
        </uui-box>

        ${!(this.#workspaceContext?.isNew ?? true) && this._product?.id
          ? html`
              <merchello-product-url-history-panel
                productRootId=${this._product.id}
                productName=${this._formData.rootName || this._product.rootName || ""}
                .currentRootUrl=${this._product.rootUrl ?? null}
                ?canWrite=${this.#permissions.has(MERCHELLO_PERMISSIONS.catalogWrite)}
                .refreshToken=${this._seoHistoryRefreshToken}
                @pending-count-change=${this._handlePendingUrlCountChange}>
              </merchello-product-url-history-panel>
            `
          : nothing}
      </div>
    `;
  }

  private _handlePendingUrlCountChange(e: CustomEvent<PendingUrlCountChangeDetail>): void {
    this._pendingUrlChangeCount = e.detail.pendingCount;
  }

  private async _handleTranslationSaved(): Promise<void> {
    this._seoHistoryRefreshToken++;
    if (!this._product?.id) return;
    const { data } = await MerchelloApi.getProductUrlHistory(this._product.id, 0);
    if (!this.#isConnected || !data) return;
    this._pendingUrlChangeCount = data.length;
  }

  private _renderGoogleSearchPreview(): unknown {
    const pageTitle =
      this._formData.pageTitle ||
      this._formData.rootName ||
      localizeTerm(this, "merchelloProducts_searchPreviewDefaultTitle", "Product Title");
    const metaDescription =
      this._formData.metaDescription ||
      localizeTerm(
        this,
        "merchelloProducts_searchPreviewDefaultDesc",
        "No meta description set. Add a description to improve search visibility.",
      );
    const rootSlug = (this._formData.rootUrl || "").trim().replace(/^\/+/, "");
    const url =
      this._formData.canonicalUrl?.trim() ||
      (rootSlug ? `https://yourstore.com/${rootSlug}` : "https://yourstore.com/products/product-name");

    // Parse URL into breadcrumb format (how Google now displays URLs)
    const urlBreadcrumb = this._formatUrlAsBreadcrumb(url);

    // Google recommended limits (what Google displays before truncating)
    const titleRecommended = 60;
    const descRecommended = 160;

    const titleOverRecommended = pageTitle.length > titleRecommended;
    const descOverRecommended = metaDescription.length > descRecommended;

    // Show truncated version as Google would display it
    const displayTitle = titleOverRecommended ? pageTitle.substring(0, titleRecommended - 3) + "..." : pageTitle;
    const displayDescription = descOverRecommended ? metaDescription.substring(0, descRecommended - 3) + "..." : metaDescription;
    const truncateWarning = localizeTerm(this, "merchelloProducts_googleMayTruncate", "(Google may truncate)");

    return html`
      <div class="google-preview">
        <div class="google-preview-header">
          <div class="google-preview-favicon">
            <uui-icon name="icon-globe"></uui-icon>
          </div>
          <div class="google-preview-site">
            <div class="google-preview-site-name">
              ${localizeTerm(this, "merchelloProducts_searchPreviewSiteName", "Your Store")}
            </div>
            <div class="google-preview-url">${urlBreadcrumb}</div>
          </div>
        </div>
        <div class="google-preview-title">${displayTitle}</div>
        <div class="google-preview-description">${displayDescription}</div>
      </div>
      <div class="google-preview-stats">
        <span class="${titleOverRecommended ? "stat-warning" : "stat-ok"}">
          ${localizeTerm(
            this,
            "merchelloProducts_seoTitleCharCount",
            "Title: %0%/%1% chars",
            pageTitle.length,
            titleRecommended,
          )}
          ${titleOverRecommended ? truncateWarning : ""}
        </span>
        <span class="${descOverRecommended ? "stat-warning" : "stat-ok"}">
          ${localizeTerm(
            this,
            "merchelloProducts_seoDescriptionCharCount",
            "Description: %0%/%1% chars",
            metaDescription.length,
            descRecommended,
          )}
          ${descOverRecommended ? truncateWarning : ""}
        </span>
      </div>
    `;
  }

  /**
   * Formats a URL as a breadcrumb string for Google Search preview.
   * Uses utility function from variant-helpers.
   */
  private _formatUrlAsBreadcrumb(url: string): string {
    return formatUrlAsBreadcrumb(url);
  }

  private _addProductTag(): void {
    const raw = this._tagInput.trim();
    if (!raw) return;
    const parts = raw
      .split(",")
      .map((t) => t.trim())
      .filter((t) => t.length > 0);
    if (parts.length === 0) return;

    const current = [...(this._formData.tags ?? [])];
    let skippedDuplicate = false;
    let truncated = false;
    for (const part of parts) {
      const normalized = part.length > 100 ? part.slice(0, 100) : part;
      if (part.length > 100) truncated = true;
      if (current.some((existing) => existing.toLowerCase() === normalized.toLowerCase())) {
        skippedDuplicate = true;
        continue;
      }
      current.push(normalized);
    }
    this._formData = { ...this._formData, tags: current };
    this._tagInput = "";
    if (truncated) {
      this._tagFeedback = localizeTerm(
        this,
        "merchelloProducts_tagTruncatedNotice",
        "Tags are limited to 100 characters.",
      );
    } else if (skippedDuplicate) {
      this._tagFeedback = localizeTerm(
        this,
        "merchelloProducts_tagDuplicateNotice",
        "Tag is already added.",
      );
    } else {
      this._tagFeedback = null;
    }
  }

  private _removeProductTag(tag: string): void {
    const next = (this._formData.tags ?? []).filter((t) => t !== tag);
    this._formData = { ...this._formData, tags: next };
    this._tagFeedback = null;
  }

  private async _handleCloneProduct(): Promise<void> {
    if (!this._product?.id || !this.#modalManager) return;

    const modal = this.#modalManager.open(this, MERCHELLO_CLONE_PRODUCT_MODAL, {
      data: {
        productRootId: this._product.id,
        productName: this._product.rootName,
        isDigitalProduct: this._product.isDigitalProduct,
      },
    });

    const value = await modal.onSubmit().catch(() => undefined);
    if (!this.#isConnected || !value?.isCloned || !value.clonedProductId) return;

    this.#notificationContext?.peek("positive", {
      data: {
        headline: localizeTerm(this, "merchelloProducts_productClonedHeadline", "Product cloned"),
        message: localizeTerm(
          this,
          "merchelloProducts_productClonedMessage",
          "Created draft copy '%0%'.",
          value.clonedProductName ?? "",
        ),
      },
    });

    this.#saveShortcut?.allowNextNavigation();
    navigateToProductDetail(value.clonedProductId);
  }

  private _getInlineVariantWarehouses(): Array<{ id: string; name: string }> {
    const map = new Map<string, string>();
    for (const variant of this._product?.variants ?? []) {
      for (const ws of variant.warehouseStock ?? []) {
        if (!map.has(ws.warehouseId)) {
          map.set(
            ws.warehouseId,
            ws.warehouseName || localizeTerm(this, "merchelloProducts_unnamedWarehouse", "Unnamed Warehouse"),
          );
        }
      }
    }
    return Array.from(map.entries()).map(([id, name]) => ({ id, name }));
  }

  private _hasInlineFieldErrors(): boolean {
    return Object.values(this._inlineVariantFieldErrors).some(
      (entry) =>
        Boolean(entry.price) ||
        Boolean(entry.stockByWarehouse && Object.keys(entry.stockByWarehouse).length > 0),
    );
  }

  private _setInlineVariantField(
    variant: ProductVariantDto,
    field: "sku" | "price" | "stock",
    rawValue: string,
  ): void {
    const currentEdit = { ...(this._inlineVariantEdits[variant.id] ?? {}) };
    const nextRawAll = { ...this._inlineVariantRawInputs };
    const currentRaw = { ...(nextRawAll[variant.id] ?? {}) };
    const nextErrAll = { ...this._inlineVariantFieldErrors };
    const currentErr = { ...(nextErrAll[variant.id] ?? {}) };

    if (this._inlineVariantErrors[variant.id]) {
      const nextRowErrors = { ...this._inlineVariantErrors };
      delete nextRowErrors[variant.id];
      this._inlineVariantErrors = nextRowErrors;
    }

    if (field === "sku") {
      const nextSku = rawValue;
      if (nextSku === (variant.sku ?? "")) {
        delete currentEdit.sku;
      } else {
        currentEdit.sku = nextSku;
      }
    } else if (field === "price") {
      const trimmed = rawValue.trim();
      const parsed = trimmed === "" ? Number.NaN : Number(trimmed);
      if (trimmed === "" || !Number.isFinite(parsed) || parsed < 0) {
        currentRaw.price = rawValue;
        currentErr.price = localizeTerm(
          this,
          "merchelloProducts_inlineInvalidPrice",
          "Enter a non-negative price.",
        );
        delete currentEdit.price;
      } else {
        delete currentErr.price;
        if (parsed === variant.price) {
          delete currentEdit.price;
          delete currentRaw.price;
        } else {
          currentEdit.price = parsed;
          currentRaw.price = rawValue;
        }
      }
    } else if (field === "stock") {
      const whId = this._inlineStockWarehouseId || variant.warehouseStock?.[0]?.warehouseId;
      if (!whId) return;
      const trimmed = rawValue.trim();
      const nextRawStock = { ...(currentRaw.stockByWarehouse ?? {}) };
      const nextErrStock = { ...(currentErr.stockByWarehouse ?? {}) };
      const nextStockMap = { ...(currentEdit.stockByWarehouse ?? {}) };

      if (!/^\d+$/.test(trimmed)) {
        nextRawStock[whId] = rawValue;
        nextErrStock[whId] = localizeTerm(
          this,
          "merchelloProducts_inlineInvalidStock",
          "Enter a whole number (0 or greater).",
        );
        delete nextStockMap[whId];
      } else {
        const parsed = Number.parseInt(trimmed, 10);
        delete nextErrStock[whId];
        const baseWs = variant.warehouseStock?.find((ws) => ws.warehouseId === whId);
        if (baseWs && parsed === baseWs.stock) {
          delete nextStockMap[whId];
          delete nextRawStock[whId];
        } else {
          nextStockMap[whId] = parsed;
          nextRawStock[whId] = rawValue;
        }
      }

      if (Object.keys(nextStockMap).length > 0) {
        currentEdit.stockByWarehouse = nextStockMap;
      } else {
        delete currentEdit.stockByWarehouse;
      }
      if (Object.keys(nextRawStock).length > 0) {
        currentRaw.stockByWarehouse = nextRawStock;
      } else {
        delete currentRaw.stockByWarehouse;
      }
      if (Object.keys(nextErrStock).length > 0) {
        currentErr.stockByWarehouse = nextErrStock;
      } else {
        delete currentErr.stockByWarehouse;
      }
    }

    const nextAll = { ...this._inlineVariantEdits };
    const hasAnyChange =
      currentEdit.sku !== undefined ||
      currentEdit.price !== undefined ||
      (currentEdit.stockByWarehouse && Object.keys(currentEdit.stockByWarehouse).length > 0);
    if (hasAnyChange) {
      nextAll[variant.id] = currentEdit;
    } else {
      delete nextAll[variant.id];
    }

    const hasAnyRaw =
      currentRaw.price !== undefined ||
      (currentRaw.stockByWarehouse && Object.keys(currentRaw.stockByWarehouse).length > 0);
    if (hasAnyRaw) {
      nextRawAll[variant.id] = currentRaw;
    } else {
      delete nextRawAll[variant.id];
    }

    const hasAnyErr =
      currentErr.price !== undefined ||
      (currentErr.stockByWarehouse && Object.keys(currentErr.stockByWarehouse).length > 0);
    if (hasAnyErr) {
      nextErrAll[variant.id] = currentErr;
    } else {
      delete nextErrAll[variant.id];
    }

    this._inlineVariantEdits = nextAll;
    this._inlineVariantRawInputs = nextRawAll;
    this._inlineVariantFieldErrors = nextErrAll;
  }

  private _discardInlineVariantEdits(): void {
    this._inlineVariantEdits = {};
    this._inlineVariantRawInputs = {};
    this._inlineVariantFieldErrors = {};
    this._inlineVariantErrors = {};
  }

  private async _saveInlineVariantEdits(notify = true): Promise<string | null> {
    if (!this._product?.id) return null;

    if (this._hasInlineFieldErrors()) {
      const msg = localizeTerm(
        this,
        "merchelloProducts_fixInlineVariantErrors",
        "Fix invalid inline variant values before saving.",
      );
      if (notify) {
        this.#notificationContext?.peek("danger", {
          data: {
            headline: localizeTerm(this, "merchelloProducts_validationFailed", "Validation failed"),
            message: msg,
          },
        });
      }
      return msg;
    }

    const entries = Object.entries(this._inlineVariantEdits);
    if (entries.length === 0) return null;

    this._isSavingInlineVariants = true;
    const errors: string[] = [];
    const succeededVariants: ProductVariantDto[] = [];
    const remainingEdits = { ...this._inlineVariantEdits };
    const remainingRaw = { ...this._inlineVariantRawInputs };
    const nextRowErrors: Record<string, string> = {};
    let updatedCount = 0;

    for (const [variantId, edit] of entries) {
      const variant = this._product.variants.find((v) => v.id === variantId);
      if (!variant) {
        delete remainingEdits[variantId];
        delete remainingRaw[variantId];
        continue;
      }

      const stockUpdates =
        edit.stockByWarehouse && Object.keys(edit.stockByWarehouse).length > 0
          ? Object.entries(edit.stockByWarehouse).map(([warehouseId, stock]) => {
              const existing = variant.warehouseStock?.find((ws) => ws.warehouseId === warehouseId);
              return {
                warehouseId,
                stock,
                reorderPoint: existing?.reorderPoint ?? null,
                trackStock: existing?.trackStock ?? true,
                allowBackorder: existing?.allowBackorder ?? false,
                backorderLimit: existing?.backorderLimit ?? null,
              };
            })
          : undefined;

      const { data, error } = await MerchelloApi.updateVariant(this._product.id, variantId, {
        ...(edit.sku !== undefined ? { sku: edit.sku } : {}),
        ...(edit.price !== undefined ? { price: edit.price } : {}),
        ...(stockUpdates ? { warehouseStock: stockUpdates } : {}),
      });

      if (!this.#isConnected) return null;

      if (error) {
        nextRowErrors[variantId] = error.message;
        errors.push(`${variant.name || variant.sku || variantId}: ${error.message}`);
      } else {
        updatedCount++;
        delete remainingEdits[variantId];
        delete remainingRaw[variantId];
        if (data) {
          succeededVariants.push(data);
        }
      }
    }

    this._isSavingInlineVariants = false;
    this._inlineVariantEdits = remainingEdits;
    this._inlineVariantRawInputs = remainingRaw;
    this._inlineVariantErrors = nextRowErrors;

    // Patch succeeded variants in place without triggering a full workspace reload that would wipe unsaved root edits
    if (succeededVariants.length > 0 && this.#workspaceContext) {
      this.#skipFormSyncOnce = true;
      this.#workspaceContext.patchVariants(succeededVariants);
    }

    if (errors.length > 0) {
      const errorMsg = errors.join("; ");
      this.#notificationContext?.peek(updatedCount > 0 ? "warning" : "danger", {
        data: {
          headline:
            updatedCount > 0
              ? localizeTerm(this, "merchelloProducts_partialSuccess", "Partial success")
              : localizeTerm(this, "merchelloProducts_failedToSaveVariantData", "Failed to save variant data"),
          message: errorMsg,
        },
      });
      return errorMsg;
    }

    if (notify) {
      this.#notificationContext?.peek("positive", {
        data: {
          headline: localizeTerm(this, "merchelloProducts_inlineVariantsSavedHeadline", "Variants updated"),
          message:
            updatedCount === 1
              ? localizeTerm(this, "merchelloProducts_batchUpdatedSingleSuccess", "1 variant updated successfully.")
              : localizeTerm(
                  this,
                  "merchelloProducts_batchUpdatedPluralSuccess",
                  "%0% variants updated successfully.",
                  updatedCount,
                ),
        },
      });
    }

    return null;
  }

  private _renderVariantsTab(): unknown {
    const allVariants = this._product?.variants ?? [];
    const canWriteCatalog = this.#permissions.has(MERCHELLO_PERMISSIONS.catalogWrite);
    const inlineWarehouses = this._getInlineVariantWarehouses();
    const activeStockWhId = this._inlineStockWarehouseId || inlineWarehouses[0]?.id || "";
    const inlineDirtyIds = new Set([
      ...Object.keys(this._inlineVariantEdits),
      ...Object.keys(this._inlineVariantRawInputs),
    ]);
    const inlineDirtyCount = inlineDirtyIds.size;
    const hasInlineErrors = this._hasInlineFieldErrors();

    const searchQuery = this._variantSearchTerm.trim().toLowerCase();
    const variants = searchQuery
      ? allVariants.filter((variant) => {
          const name = (variant.name ?? "").toLowerCase();
          const sku = (variant.sku ?? "").toLowerCase();
          const optionDesc = (this._getVariantOptionDescription(variant) ?? "").toLowerCase();
          return name.includes(searchQuery) || sku.includes(searchQuery) || optionDesc.includes(searchQuery);
        })
      : allVariants;
    const selectedCount = this._selectedVariantIds.length;
    const visibleSelectedCount = variants.filter((v) => this._selectedVariantIds.includes(v.id)).length;
    const allSelected = variants.length > 0 && visibleSelectedCount === variants.length;
    const partiallySelected = visibleSelectedCount > 0 && visibleSelectedCount < variants.length;

    return html`
      <div class="tab-content">
        <div class="section-header">
          <div>
            <h3>
              ${localizeTerm(
                this,
                "merchelloProducts_productVariantsHeading",
                "Product Variants (%0%)",
                allVariants.length,
              )}
            </h3>
            <p class="section-description">
              ${localizeTerm(
                this,
                "merchelloProducts_productVariantsInlineDescription",
                "Edit SKU, price, and stock inline, click a variant name for full details, or select rows for batch updates.",
              )}
            </p>
          </div>
          <div class="variants-header-actions">
            ${!this._isSimpleMode && !this._formData.isDigitalProduct && inlineWarehouses.length > 1
              ? html`
                  <uui-select
                    label=${localizeTerm(this, "merchelloProducts_inlineStockWarehouse", "Stock Location")}
                    .options=${inlineWarehouses.map((w) => ({
                      name: w.name,
                      value: w.id,
                      selected: w.id === activeStockWhId,
                    }))}
                    @change=${(e: Event) => {
                      this._inlineStockWarehouseId = (e.target as HTMLSelectElement).value;
                    }}>
                  </uui-select>
                `
              : nothing}
            ${allVariants.length > 5
              ? html`
                  <uui-input
                    type="search"
                    label=${localizeTerm(this, "merchelloProducts_filterVariants", "Filter variants")}
                    placeholder=${localizeTerm(
                      this,
                      "merchelloProducts_filterVariantsPlaceholder",
                      "Filter variants by name or SKU...",
                    )}
                    .value=${this._variantSearchTerm}
                    @input=${(e: Event) => {
                      this._variantSearchTerm = (e.target as HTMLInputElement).value;
                    }}>
                    <uui-icon name="icon-search" slot="prepend"></uui-icon>
                  </uui-input>
                `
              : nothing}
            ${canWriteCatalog
              ? html`
                  <uui-button
                    look="primary"
                    color="positive"
                    label=${localizeTerm(this, "merchelloProducts_batchUpdate", "Batch Update")}
                    @click=${this._openBatchUpdateModal}
                    ?disabled=${selectedCount === 0}>
                    ${localizeTerm(this, "merchelloProducts_batchUpdateCount", "Batch Update (%0%)", selectedCount)}
                  </uui-button>
                `
              : nothing}
          </div>
        </div>

        ${inlineDirtyCount > 0 && canWriteCatalog
          ? html`
              <div class="inline-save-bar">
                <span>
                  ${localizeTerm(
                    this,
                    "merchelloProducts_inlineDirtyCount",
                    "%0% variant(s) have unsaved inline edits.",
                    inlineDirtyCount,
                  )}
                </span>
                <div class="inline-save-actions">
                  <uui-button
                    look="secondary"
                    compact
                    ?disabled=${this._isSavingInlineVariants}
                    label=${localizeTerm(this, "merchelloCommon_discard", "Discard")}
                    @click=${this._discardInlineVariantEdits}>
                    ${localizeTerm(this, "merchelloCommon_discard", "Discard")}
                  </uui-button>
                  <uui-button
                    look="primary"
                    color="positive"
                    compact
                    ?disabled=${this._isSavingInlineVariants || hasInlineErrors}
                    label=${localizeTerm(this, "merchelloProducts_saveVariantChanges", "Save Variant Changes")}
                    @click=${() => this._saveInlineVariantEdits(true)}>
                    ${this._isSavingInlineVariants
                      ? localizeTerm(this, "merchelloCommon_saving", "Saving...")
                      : localizeTerm(this, "merchelloProducts_saveVariantChanges", "Save Variant Changes")}
                  </uui-button>
                </div>
              </div>
            `
          : nothing}

        <div class="table-container">
          <uui-table class="merchello-table">
            <uui-table-head>
              ${canWriteCatalog
                ? html`
                    <uui-table-head-cell style="width: 56px;">
                      <uui-checkbox
                        aria-label=${localizeTerm(this, "merchelloProducts_selectAllVariants", "Select all variants")}
                        .checked=${live(allSelected)}
                        .indeterminate=${live(partiallySelected)}
                        @change=${(e: Event) =>
                          this._handleSelectAllVariants((e.target as HTMLInputElement).checked, variants)}>
                      </uui-checkbox>
                    </uui-table-head-cell>
                  `
                : nothing}
              <uui-table-head-cell style="width: 60px;">
                ${localizeTerm(this, "merchelloCommon_default", "Default")}
              </uui-table-head-cell>
              <uui-table-head-cell>${localizeTerm(this, "merchelloProducts_variant", "Variant")}</uui-table-head-cell>
              <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_sku", "SKU")}</uui-table-head-cell>
              <uui-table-head-cell class="numeric-col">${localizeTerm(this, "merchelloCommon_price", "Price")}</uui-table-head-cell>
              <uui-table-head-cell class="numeric-col">${localizeTerm(this, "merchelloProducts_stock", "Stock")}</uui-table-head-cell>
              <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_status", "Status")}</uui-table-head-cell>
            </uui-table-head>
            ${variants.map((variant) =>
              this._renderVariantRow(variant, this._selectedVariantIds.includes(variant.id), activeStockWhId, canWriteCatalog),
            )}
          </uui-table>
        </div>
      </div>
    `;
  }

  private _handleVariantSelection(variantId: string, checked: boolean): void {
    if (!this.#permissions.has(MERCHELLO_PERMISSIONS.catalogWrite)) return;
    if (checked) {
      if (!this._selectedVariantIds.includes(variantId)) {
        this._selectedVariantIds = [...this._selectedVariantIds, variantId];
      }
      return;
    }

    this._selectedVariantIds = this._selectedVariantIds.filter((id) => id !== variantId);
  }

  private _handleSelectAllVariants(checked: boolean, filteredVariants: ProductVariantDto[]): void {
    if (!this.#permissions.has(MERCHELLO_PERMISSIONS.catalogWrite)) return;
    const visibleIds = filteredVariants.map((variant) => variant.id);
    const visibleSet = new Set(visibleIds);
    if (!checked) {
      this._selectedVariantIds = this._selectedVariantIds.filter((id) => !visibleSet.has(id));
      return;
    }

    this._selectedVariantIds = Array.from(new Set([...this._selectedVariantIds, ...visibleIds]));
  }

  private _getSelectedVariants(): ProductVariantDto[] {
    if (!this._product) return [];
    const selected = new Set(this._selectedVariantIds);
    return this._product.variants.filter((variant) => selected.has(variant.id));
  }

  private async _openBatchUpdateModal(): Promise<void> {
    if (!this._product || !this.#modalManager || !this.#permissions.has(MERCHELLO_PERMISSIONS.catalogWrite)) return;

    const selectedVariants = this._getSelectedVariants();
    if (selectedVariants.length === 0) return;

    const modal = this.#modalManager.open(this, MERCHELLO_VARIANT_BATCH_UPDATE_MODAL, {
      data: {
        productRootId: this._product.id,
        variants: selectedVariants.map((variant) => ({ ...variant })),
      },
    });

    const result = await modal.onSubmit().catch(() => undefined);
    if (!this.#isConnected || !result?.isSaved) return;

    this.#notificationContext?.peek("positive", {
      data: {
        headline: localizeTerm(this, "merchelloProducts_batchUpdateComplete", "Batch update complete"),
        message:
          result.updatedCount === 1
            ? localizeTerm(this, "merchelloProducts_batchUpdatedSingleSuccess", "1 variant updated successfully.")
            : localizeTerm(
                this,
                "merchelloProducts_batchUpdatedPluralSuccess",
                "%0% variants updated successfully.",
                result.updatedCount ?? 0,
              ),
      },
    });

    this._selectedVariantIds = [];
    await this.#workspaceContext?.reload();
  }

  private _isVariantRowInteractiveTarget(e: Event): boolean {
    const interactiveTags = new Set([
      "A",
      "BUTTON",
      "UUI-BUTTON",
      "INPUT",
      "UUI-INPUT",
      "SELECT",
      "UUI-SELECT",
      "UUI-CHECKBOX",
      "UUI-RADIO",
    ]);
    return e
      .composedPath()
      .some((node) => node instanceof HTMLElement && interactiveTags.has(node.tagName));
  }

  private _handleVariantRowClick(e: Event, variant: ProductVariantDto): void {
    if (!this._product?.id || this._isVariantRowInteractiveTarget(e)) return;
    navigateToVariantDetail(this._product.id, variant.id);
  }

  private _handleVariantRowKeydown(e: KeyboardEvent, variant: ProductVariantDto): void {
    if (e.key !== "Enter" && e.key !== " ") return;
    if (!this._product?.id || this._isVariantRowInteractiveTarget(e)) return;
    e.preventDefault();
    navigateToVariantDetail(this._product.id, variant.id);
  }

  private _renderVariantRow(
    variant: ProductVariantDto,
    isSelected: boolean,
    activeStockWhId: string,
    canWriteCatalog: boolean,
  ): unknown {
    const variantHref = this._product ? getVariantDetailHref(this._product.id, variant.id) : "";
    const optionDescription = this._getVariantOptionDescription(variant);
    const canBeDefault = variant.canBeDefault;
    const disabledTitle = !canBeDefault
      ? localizeTerm(
          this,
          "merchelloProducts_cannotSetDefaultTooltip",
          "Cannot set as default: variant is unavailable or out of stock",
        )
      : "";
    const variantDisplayName = variant.name || localizeTerm(this, "merchelloProducts_unnamed", "Unnamed");
    const edit = this._inlineVariantEdits[variant.id];
    const rawInputs = this._inlineVariantRawInputs[variant.id];
    const fieldErrors = this._inlineVariantFieldErrors[variant.id];
    const rowError = this._inlineVariantErrors[variant.id];
    const skuValue = edit?.sku !== undefined ? edit.sku : (variant.sku ?? "");
    const priceDisplayValue =
      rawInputs?.price !== undefined
        ? rawInputs.price
        : String(edit?.price !== undefined ? edit.price : variant.price);
    const targetWs = activeStockWhId
      ? variant.warehouseStock?.find((ws) => ws.warehouseId === activeStockWhId)
      : variant.warehouseStock?.[0];
    const stockDisplayValue =
      targetWs && rawInputs?.stockByWarehouse?.[targetWs.warehouseId] !== undefined
        ? rawInputs.stockByWarehouse[targetWs.warehouseId]
        : String(
            targetWs && edit?.stockByWarehouse?.[targetWs.warehouseId] !== undefined
              ? edit.stockByWarehouse[targetWs.warehouseId]
              : (targetWs?.stock ?? 0),
          );
    const stockError = targetWs ? fieldErrors?.stockByWarehouse?.[targetWs.warehouseId] : undefined;
    const isRowDirty = Boolean(edit || rawInputs);
    const currencyStep = getCurrencyStep();
    const currencySymbol = getCurrencySymbol();

    return html`
      <uui-table-row
        class="clickable ${isRowDirty ? "inline-dirty-row" : ""} ${rowError ? "inline-error-row" : ""}"
        tabindex="0"
        @click=${(e: Event) => this._handleVariantRowClick(e, variant)}
        @keydown=${(e: KeyboardEvent) => this._handleVariantRowKeydown(e, variant)}>
        ${canWriteCatalog
          ? html`
              <uui-table-cell @click=${(e: Event) => e.stopPropagation()}>
                <uui-checkbox
                  aria-label=${localizeTerm(this, "merchelloProducts_selectVariantAria", "Select %0% variant", variantDisplayName)}
                  .checked=${live(isSelected)}
                  @change=${(e: Event) => this._handleVariantSelection(variant.id, (e.target as HTMLInputElement).checked)}
                  @click=${(e: Event) => e.stopPropagation()}>
                </uui-checkbox>
              </uui-table-cell>
            `
          : nothing}
        <uui-table-cell>
          <uui-radio
            aria-label=${localizeTerm(
              this,
              "merchelloProducts_setDefaultVariantAria",
              "Set %0% as default variant",
              variantDisplayName,
            )}
            name="default-variant-${variant.productRootId}"
            ?checked=${variant.default}
            ?disabled=${!canBeDefault || !canWriteCatalog}
            title=${disabledTitle}
            @click=${(e: Event) => {
              e.preventDefault();
              if (canWriteCatalog && canBeDefault) {
                this._handleSetDefaultVariant(variant.id);
              }
            }}>
          </uui-radio>
        </uui-table-cell>
        <uui-table-cell>
          <div class="variant-name-cell">
            <a href=${variantHref} class="variant-link">${variantDisplayName}</a>
            ${optionDescription ? html`<span class="variant-options-text">${optionDescription}</span>` : nothing}
            ${rowError ? html`<span class="inline-row-error" role="alert">${rowError}</span>` : nothing}
          </div>
        </uui-table-cell>
        <uui-table-cell @click=${(e: Event) => e.stopPropagation()}>
          ${canWriteCatalog
            ? html`
                <uui-input
                  class="inline-grid-input inline-sku-input"
                  type="text"
                  label=${localizeTerm(this, "merchelloCommon_sku", "SKU")}
                  .value=${skuValue}
                  @input=${(e: Event) =>
                    this._setInlineVariantField(variant, "sku", (e.target as HTMLInputElement).value)}>
                </uui-input>
              `
            : variant.sku || "-"}
        </uui-table-cell>
        <uui-table-cell class="numeric-col" @click=${(e: Event) => e.stopPropagation()}>
          ${canWriteCatalog
            ? html`
                <div class="inline-field-wrap">
                  <uui-input
                    class="inline-grid-input inline-num-input"
                    type="number"
                    min="0"
                    step=${currencyStep}
                    ?error=${Boolean(fieldErrors?.price)}
                    error-message=${fieldErrors?.price ?? ""}
                    label=${localizeTerm(this, "merchelloCommon_price", "Price")}
                    .value=${priceDisplayValue}
                    @input=${(e: Event) =>
                      this._setInlineVariantField(variant, "price", (e.target as HTMLInputElement).value)}>
                    <span slot="prepend" class="inline-currency-prefix">${currencySymbol}</span>
                  </uui-input>
                  ${fieldErrors?.price ? html`<span class="inline-field-error" role="alert">${fieldErrors.price}</span>` : nothing}
                </div>
              `
            : formatCurrency(variant.price)}
        </uui-table-cell>
        <uui-table-cell class="numeric-col" @click=${(e: Event) => e.stopPropagation()}>
          ${canWriteCatalog && !this._formData.isDigitalProduct && targetWs && targetWs.trackStock
            ? html`
                <div class="inline-field-wrap">
                  <div class="inline-stock-cell">
                    <uui-input
                      class="inline-grid-input inline-stock-input"
                      type="number"
                      min="0"
                      step="1"
                      ?error=${Boolean(stockError)}
                      error-message=${stockError ?? ""}
                      label=${localizeTerm(this, "merchelloProducts_stock", "Stock")}
                      .value=${stockDisplayValue}
                      @input=${(e: Event) =>
                        this._setInlineVariantField(variant, "stock", (e.target as HTMLInputElement).value)}>
                    </uui-input>
                    ${targetWs.reservedStock > 0
                      ? html`<span class="inline-stock-hint">
                          ${localizeTerm(this, "merchelloProducts_reservedCount", "%0% reserved", targetWs.reservedStock)}
                        </span>`
                      : nothing}
                  </div>
                  ${stockError ? html`<span class="inline-field-error" role="alert">${stockError}</span>` : nothing}
                </div>
              `
            : html`
                <span
                  class="badge ${variant.stockStatusCssClass}"
                  title=${localizeStatusLabel(this, variant.stockStatusLabel, variant.stockStatusCssClass)}>
                  ${variant.totalStock}
                </span>
              `}
        </uui-table-cell>
        <uui-table-cell>
          <span class="badge ${variant.availableForPurchase ? "badge-positive" : "badge-danger"}">
            ${variant.availableForPurchase
              ? localizeTerm(this, "merchelloProducts_available", "Available")
              : localizeTerm(this, "merchelloProducts_unavailable", "Unavailable")}
          </span>
        </uui-table-cell>
      </uui-table-row>
    `;
  }

  /**
   * Parses the variant's option key and returns a human-readable description
   * of the option value combination (e.g., "Red / Large / Cotton").
   * Uses utility function from variant-helpers.
   */
  private _getVariantOptionDescription(variant: ProductVariantDto): string | null {
    if (!this._product) return null;
    return getVariantOptionDescription(variant, this._product.productOptions);
  }

  private async _handleSetDefaultVariant(variantId: string): Promise<void> {
    if (!this._product || !this.#permissions.has(MERCHELLO_PERMISSIONS.catalogWrite)) return;

    // Skip if this variant is already the default
    const clickedVariant = this._product.variants.find(v => v.id === variantId);
    if (clickedVariant?.default) return;

    const productRootId = this._product.id;

    // Optimistic UI update - immediately show new default
    const updatedVariants = this._product.variants.map(v => ({
      ...v,
      default: v.id === variantId
    }));
    this._product = { ...this._product, variants: updatedVariants };

    try {
      const { error } = await MerchelloApi.setDefaultVariant(productRootId, variantId);

      if (!error) {
        this.#notificationContext?.peek("positive", {
          data: { headline: localizeTerm(this, "merchelloProducts_defaultVariantUpdated", "Default variant updated"), message: "" },
        });
        // Reload to sync with server state
        await this.#workspaceContext?.reload();
      } else {
        this.#notificationContext?.peek("danger", {
          data: {
            headline: localizeTerm(this, "merchelloProducts_failedToSetDefaultVariant", "Failed to set default variant"),
            message: error.message,
          },
        });
        // Revert optimistic update on error
        await this.#workspaceContext?.reload();
      }
    } catch {
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(this, "merchelloStatus_error", "Error"),
          message: localizeTerm(this, "merchelloProducts_unexpectedError", "An unexpected error occurred"),
        },
      });
      // Revert optimistic update on error
      await this.#workspaceContext?.reload();
    }
  }

  /**
   * Renders the Basic Info tab for single-variant products using shared component
   */
  private _renderBasicInfoTab(): unknown {
    return html`
      <div class="tab-content">
        <merchello-variant-basic-info
          .formData=${this._variantFormData}
          .fieldErrors=${this._variantFieldErrors}
          @variant-change=${(e: CustomEvent) => (this._variantFormData = e.detail)}>
        </merchello-variant-basic-info>
      </div>
    `;
  }

  /**
   * Renders the Shopping Feed tab for single-variant products using shared component
   */
  private _renderShoppingFeedTab(): unknown {
    const isSingleVariant = this._isSingleVariant();
    return html`
      <div class="tab-content">
        <uui-box headline=${localizeTerm(this, "merchelloProducts_productFeedDefaults", "Product Feed Defaults")}>
          <umb-property-dataset
            .value=${this._getRootFeedDatasetValue()}
            @change=${this._handleRootFeedDatasetChange}>
            <umb-property
              alias="shoppingFeedBrand"
              label=${localizeTerm(this, "merchelloProducts_defaultBrand", "Default Brand")}
              description=${isSingleVariant
                ? localizeTerm(
                    this,
                    "merchelloProducts_defaultBrandSingleDescription",
                    "Brand used in shopping feeds for this product.",
                  )
                : localizeTerm(
                    this,
                    "merchelloProducts_defaultBrandMultiDescription",
                    "Used when a variant does not define a brand override.",
                  )}
              property-editor-ui-alias="Umb.PropertyEditorUi.TextBox"
              .config=${[{ alias: "maxChars", value: 150 }]}>
            </umb-property>

            <umb-property
              alias="shoppingFeedCondition"
              label=${localizeTerm(this, "merchelloProducts_defaultCondition", "Default Condition")}
              description=${isSingleVariant
                ? localizeTerm(
                    this,
                    "merchelloProducts_defaultConditionSingleDescription",
                    "Google condition for this product in shopping feeds.",
                  )
                : localizeTerm(
                    this,
                    "merchelloProducts_defaultConditionMultiDescription",
                    "Default Google condition for variants. Variants can override this.",
                  )}
              property-editor-ui-alias="Umb.PropertyEditorUi.Dropdown"
              .config=${[{
                alias: "items",
                value: [
                  { name: localizeTerm(this, "merchelloProducts_conditionNew", "New"), value: "new" },
                  { name: localizeTerm(this, "merchelloProducts_conditionUsed", "Used"), value: "used" },
                  { name: localizeTerm(this, "merchelloProducts_conditionRefurbished", "Refurbished"), value: "refurbished" },
                ],
              }]}>
            </umb-property>
          </umb-property-dataset>
        </uui-box>

        ${isSingleVariant
          ? html`
              <merchello-variant-feed-settings
                .formData=${this._variantFormData}
                .hideDefaultsOverrides=${true}
                @variant-change=${(e: CustomEvent) => (this._variantFormData = e.detail)}>
              </merchello-variant-feed-settings>
            `
          : nothing}
      </div>
    `;
  }

  /**
   * Renders the Stock tab for single-variant physical products using shared component
   */
  private _renderStockTab(): unknown {
    if (this._formData.isDigitalProduct) {
      return html`
        <div class="tab-content">
          <uui-box class="info-banner">
            <div class="info-content">
              <uui-icon name="icon-info"></uui-icon>
              <div>
                <strong>${localizeTerm(this, "merchelloProducts_digitalProduct", "Digital Product")}</strong>
                <p>
                  ${localizeTerm(
                    this,
                    "merchelloProducts_digitalNoStockDescription",
                    "Digital products do not require warehouse inventory or shipping locations.",
                  )}
                </p>
              </div>
            </div>
          </uui-box>
        </div>
      `;
    }
    return html`
      <div class="tab-content">
        <merchello-variant-stock-display
          .warehouseStock=${this._variantFormData.warehouseStock ?? []}
          .totalAvailableStock=${this._variantFormData.totalStock ?? 0}
          .totalReservedStock=${this._variantFormData.totalReservedStock ?? 0}
          @stock-settings-change=${this._handleStockSettingsChange}
          @stock-validation-change=${this._handleStockValidationChange}>
        </merchello-variant-stock-display>
      </div>
    `;
  }

  private _handleStockValidationChange(e: CustomEvent<StockValidationChangeDetail>): void {
    this._stockValidationErrors = e.detail.errors;
  }

  private _handleStockSettingsChange(e: CustomEvent<StockSettingsChangeDetail>): void {
    const { warehouseId, stock, reorderPoint, trackStock, allowBackorder, backorderLimit, clearBackorderLimit } = e.detail;
    const updatedStock = (this._variantFormData.warehouseStock ?? []).map((ws) => {
      if (ws.warehouseId !== warehouseId) return ws;
      return {
        ...ws,
        ...(stock !== undefined && { stock }),
        ...(reorderPoint !== undefined && { reorderPoint }),
        ...(trackStock !== undefined && { trackStock }),
        ...(allowBackorder !== undefined && { allowBackorder }),
        ...(clearBackorderLimit ? { backorderLimit: null } : backorderLimit !== undefined ? { backorderLimit } : {}),
      };
    });
    this._variantFormData = { ...this._variantFormData, warehouseStock: updatedStock };
  }

  private _renderOptionsTab(): unknown {
    const canWriteCatalog = this.#permissions.has(MERCHELLO_PERMISSIONS.catalogWrite);
    if (canWriteCatalog) {
      this.#optionSorter.enable();
      this.#optionSorter.setModel(this._formData.productOptions ?? []);
    } else {
      this.#optionSorter.disable();
    }
    const options = this._formData.productOptions ?? [];
    const isNew = this.#workspaceContext?.isNew ?? true;
    const estimatedVariants = calculateEstimatedVariantCount(options);
    const maxOptions = this._optionSettings?.maxProductOptions ?? 5;
    const isAtMaxOptions = options.length >= maxOptions;

    return html`
      <div class="tab-content">
        ${isNew
          ? html`
              <uui-box class="info-banner warning">
                <div class="info-content">
                  <uui-icon name="icon-alert"></uui-icon>
                  <div>
                    <strong>${localizeTerm(this, "merchelloProducts_saveRequired", "Save Required")}</strong>
                    <p>
                      ${localizeTerm(
                        this,
                        "merchelloProducts_saveBeforeAddingOptions",
                        "You must save the product before adding options.",
                      )}
                    </p>
                  </div>
                </div>
              </uui-box>
            `
          : html`
              <uui-box class="info-banner">
                <div class="info-content">
                  <uui-icon name="icon-info"></uui-icon>
                  <div>
                    <strong>
                      ${localizeTerm(this, "merchelloProducts_aboutProductOptions", "About Product Options")}
                    </strong>
                    <p>
                      ${localizeTerm(
                        this,
                        "merchelloProducts_aboutProductOptionsDescription",
                        'Options with "Generates Variants" create all combinations (for example, 3 sizes x 4 colours = 12 variants). Options without this are add-ons that modify price.',
                      )}
                    </p>
                  </div>
                </div>
              </uui-box>
            `}

        <div class="section-header">
          <div>
            <h3>
              ${localizeTerm(this, "merchelloProducts_productOptions", "Product Options")}
              <span class="option-count">${options.length}/${maxOptions}</span>
            </h3>
            ${estimatedVariants > 0
              ? html`<small class="hint">
                  ${estimatedVariants === 1
                    ? localizeTerm(this, "merchelloProducts_willGenerateVariantSingle", "Will generate 1 variant")
                    : localizeTerm(
                        this,
                        "merchelloProducts_willGenerateVariantsPlural",
                        "Will generate %0% variants",
                        estimatedVariants,
                      )}
                </small>`
              : nothing}
          </div>
          ${canWriteCatalog
            ? html`
                <uui-button
                  look="primary"
                  color="positive"
                  label=${localizeTerm(this, "merchelloProducts_addOption", "Add Option")}
                  ?disabled=${isNew || isAtMaxOptions}
                  @click=${this._addNewOption}>
                  <uui-icon name="icon-add"></uui-icon>
                  ${localizeTerm(this, "merchelloProducts_addOption", "Add Option")}
                </uui-button>
              `
            : nothing}
        </div>

        <div class="options-list">${options.map((option) => this._renderOptionCard(option))}</div>
        ${options.length === 0 && !isNew
          ? html`
              <div class="empty-state">
                <uui-icon name="icon-layers"></uui-icon>
                <p>${localizeTerm(this, "merchelloProducts_noOptionsConfigured", "No options configured")}</p>
                <p class="hint">
                  ${localizeTerm(
                    this,
                    "merchelloProducts_noOptionsHint",
                    'Use the "Add Option" button above to add options like Size, Colour, or Material',
                  )}
                </p>
              </div>
            `
          : nothing}

      </div>
    `;
  }

  private _formatOptionUiAlias(alias: string): string {
    switch (alias.toLowerCase()) {
      case "colour":
      case "color":
        return localizeTerm(this, "merchelloProducts_colour", "Colour");
      case "dropdown":
        return localizeTerm(this, "merchelloProducts_uiDropdown", "Dropdown");
      case "radiobutton":
      case "radio":
        return localizeTerm(this, "merchelloProducts_uiRadioButtons", "Radio Buttons");
      case "checkbox":
        return localizeTerm(this, "merchelloProducts_uiCheckboxes", "Checkboxes");
      case "image":
        return localizeTerm(this, "merchelloProducts_uiImage", "Image");
      default:
        return alias.charAt(0).toUpperCase() + alias.slice(1);
    }
  }

  private _renderOptionCard(option: ProductOptionDto): unknown {
    const canWriteCatalog = this.#permissions.has(MERCHELLO_PERMISSIONS.catalogWrite);

    return html`
      <uui-box class="option-card" data-option-id=${option.id}>
        <div class="option-header">
          ${canWriteCatalog
            ? html`<uui-icon class="option-drag-handle" name="icon-navigation"></uui-icon>`
            : nothing}
          <div class="option-info">
            <strong>${option.name}</strong>
            <span class="badge ${option.isVariant ? "badge-positive" : "badge-default"}">
              ${option.isVariant
                ? localizeTerm(this, "merchelloProducts_generatesVariants", "Generates Variants")
                : localizeTerm(this, "merchelloProducts_addon", "Add-on")}
            </span>
            ${!option.isVariant
              ? html` <span class="badge badge-default">
                  ${option.isMultiSelect
                    ? localizeTerm(this, "merchelloProducts_multiSelect", "Multi-select")
                    : localizeTerm(this, "merchelloProducts_singleSelect", "Single-select")}
                </span> `
              : nothing}
            ${!option.isVariant
              ? html` <span class="badge badge-default">
                  ${option.isRequired
                    ? localizeTerm(this, "merchelloCommon_required", "Required")
                    : localizeTerm(this, "merchelloCommon_optional", "Optional")}
                </span> `
              : nothing}
            ${option.optionUiAlias
              ? html` <span class="badge badge-default">${this._formatOptionUiAlias(option.optionUiAlias)}</span> `
              : nothing}
          </div>
          ${canWriteCatalog
            ? html`
                <div class="option-actions">
                  <uui-button
                    compact
                    look="secondary"
                    @click=${() => this._editOption(option)}
                    label=${localizeTerm(this, "merchelloProducts_editOptionAria", "Edit %0%", option.name)}>
                    <uui-icon name="icon-edit"></uui-icon>
                  </uui-button>
                  <uui-button
                    compact
                    look="secondary"
                    color="danger"
                    @click=${() => this._deleteOption(option.id)}
                    label=${localizeTerm(this, "merchelloProducts_deleteOptionAria", "Delete %0%", option.name)}>
                    <uui-icon name="icon-trash"></uui-icon>
                  </uui-button>
                </div>
              `
            : nothing}
        </div>

        <div class="option-values">
          ${option.values.map((value) => this._renderOptionValue(value, option.optionUiAlias))}
          ${option.values.length === 0
            ? html`<p class="hint">${localizeTerm(this, "merchelloProducts_noOptionValuesYet", "No values added yet")}</p>`
            : nothing}
        </div>
      </uui-box>
    `;
  }

  private _renderOptionValue(value: ProductOptionValueDto, uiAlias: string | null): unknown {
    const hasAdjustments = value.priceAdjustment !== 0 || value.costAdjustment !== 0;
    const isColourUi = uiAlias?.toLowerCase() === "colour" || uiAlias?.toLowerCase() === "color";
    const formattedCostAdjustment = `${value.costAdjustment > 0 ? "+" : ""}${formatCurrency(value.costAdjustment)}`;

    return html`
      <div class="option-value-chip">
        ${isColourUi && value.hexValue
          ? html` <span class="color-swatch" style="background-color: ${value.hexValue}"></span> `
          : nothing}
        <span>${value.name}</span>
        ${hasAdjustments
          ? html`
              <span class="adjustments">
                ${value.priceAdjustment !== 0
                  ? html`<span class="price-adjustment">${value.priceAdjustment > 0 ? "+" : ""}${formatCurrency(value.priceAdjustment)}</span>`
                  : nothing}
                ${value.priceAdjustment !== 0 && value.costAdjustment !== 0
                  ? html`<span class="adjustment-separator">/</span>`
                  : nothing}
                ${value.costAdjustment !== 0
                  ? html`<span class="cost-adjustment">
                      ${localizeTerm(
                        this,
                        "merchelloProducts_costAdjustmentChip",
                        "%0% cost",
                        formattedCostAdjustment,
                      )}
                    </span>`
                  : nothing}
              </span>
            `
          : nothing}
      </div>
    `;
  }

  private async _addNewOption(): Promise<void> {
    if (!this.#modalManager || !this._optionSettings) return;

    const modal = this.#modalManager.open(this, MERCHELLO_OPTION_EDITOR_MODAL, {
      data: {
        option: undefined,
        settings: this._optionSettings,
        isDigitalProduct: Boolean(this._formData.isDigitalProduct),
      },
    });

    const result = await modal.onSubmit().catch(() => undefined);
    if (result?.isSaved && result.option) {
      // Add option to form data
      const options = this._formData.productOptions || [];
      this._formData = {
        ...this._formData,
        productOptions: [...options, result.option],
      };
      await this._saveOptions();
    }
  }

  private async _editOption(option: ProductOptionDto): Promise<void> {
    if (!this.#modalManager || !this._optionSettings) return;

    const modal = this.#modalManager.open(this, MERCHELLO_OPTION_EDITOR_MODAL, {
      data: {
        option: option,
        settings: this._optionSettings,
        isDigitalProduct: Boolean(this._formData.isDigitalProduct),
      },
    });

    const result = await modal.onSubmit().catch(() => undefined);
    if (result?.isSaved) {
      if (result.isDeleted) {
        await this._deleteOption(option.id);
      } else if (result.option) {
        // Update option in form data - spread to create mutable copy (original may be frozen)
        const options = [...(this._formData.productOptions || [])];
        const index = options.findIndex((o) => o.id === option.id);
        if (index !== -1) {
          options[index] = result.option;
          this._formData = { ...this._formData, productOptions: options };
          await this._saveOptions();
        }
      }
    }
  }

  private async _deleteOption(optionId: string): Promise<void> {
    const option = this._formData.productOptions?.find((o) => o.id === optionId);
    const optionName = option?.name || localizeTerm(this, "merchelloProducts_thisOption", "this option");

    const modalContext = this.#modalManager?.open(this, UMB_CONFIRM_MODAL, {
      data: {
        headline: localizeTerm(this, "merchelloProducts_deleteOption", "Delete Option"),
        content: localizeTerm(
          this,
          "merchelloProducts_deleteOptionConfirm",
          'Delete "%0%" and remove it from this product. This cannot be undone.',
          optionName,
        ),
        confirmLabel: localizeTerm(this, "merchelloCommon_delete", "Delete"),
        color: "danger",
      },
    });

    try {
      await modalContext?.onSubmit();
    } catch {
      return; // User cancelled
    }
    if (!this.#isConnected) return; // Component disconnected while modal was open

    const options = (this._formData.productOptions || []).filter((o) => o.id !== optionId);
    this._formData = { ...this._formData, productOptions: options };
    await this._saveOptions();
  }

  /**
   * Classifies variant structure changes to determine whether full regeneration or surgical update is needed.
   * Returns the type of change and estimated variant counts for confirmation messaging.
   */
  private _classifyVariantChanges(): {
    type: "none" | "surgical" | "full";
    removedCount: number;
    addedCount: number;
    keptCount: number;
    newTotalCount: number;
  } {
    const originalOptions = this._product?.productOptions || [];
    const newOptions = this._formData.productOptions || [];
    const currentVariantCount = this._product?.variants.length ?? 0;

    const originalVariantOptions = originalOptions.filter((o) => o.isVariant);
    const newVariantOptions = newOptions.filter((o) => o.isVariant);

    // Check if variant option set changed (requires full regeneration)
    const originalOptionIds = new Set(originalVariantOptions.map((o) => o.id));
    const newOptionIds = new Set(newVariantOptions.map((o) => o.id));

    const optionSetChanged =
      originalOptionIds.size !== newOptionIds.size ||
      [...newOptionIds].some((id) => !originalOptionIds.has(id)) ||
      [...originalOptionIds].some((id) => !newOptionIds.has(id));

    if (optionSetChanged) {
      const newVariantCount = newVariantOptions.length > 0
        ? newVariantOptions.reduce((acc, opt) => acc * (opt.values.length || 1), 1)
        : 1;
      return { type: "full", removedCount: currentVariantCount, addedCount: newVariantCount, keptCount: 0, newTotalCount: newVariantCount };
    }

    // Same option set — check for value-level changes
    let removedValueCount = 0;
    let addedValueCount = 0;

    // Build maps keyed by option ID for cross-product calculation
    // (option arrays may be in different order, so positional indexing is unsafe)
    const originalCountByOptionId = new Map(originalVariantOptions.map((opt) => [opt.id, opt.values.length]));
    const newCountByOptionId = new Map(newVariantOptions.map((opt) => [opt.id, opt.values.length]));

    for (const newOpt of newVariantOptions) {
      const originalOpt = originalVariantOptions.find((o) => o.id === newOpt.id);
      if (!originalOpt) continue;

      const originalValueIds = new Set(originalOpt.values.map((v) => v.id));
      const newValueIds = new Set(newOpt.values.map((v) => v.id));

      const removed = [...originalValueIds].filter((id) => !newValueIds.has(id)).length;
      const added = [...newValueIds].filter((id) => !originalValueIds.has(id)).length;

      if (removed > 0) {
        // Cross-product of other options' ORIGINAL counts (counting existing variants to delete)
        let otherProduct = 1;
        for (const [optId, count] of originalCountByOptionId) {
          if (optId !== newOpt.id) otherProduct *= count;
        }
        removedValueCount += removed * otherProduct;
      }
      if (added > 0) {
        // Cross-product of other options' NEW counts (counting new combinations to create)
        let otherProduct = 1;
        for (const [optId, count] of newCountByOptionId) {
          if (optId !== newOpt.id) otherProduct *= count;
        }
        addedValueCount += added * otherProduct;
      }
    }

    if (removedValueCount === 0 && addedValueCount === 0) {
      return { type: "none", removedCount: 0, addedCount: 0, keptCount: currentVariantCount, newTotalCount: currentVariantCount };
    }

    const keptCount = currentVariantCount - removedValueCount;
    return {
      type: "surgical",
      removedCount: removedValueCount,
      addedCount: addedValueCount,
      keptCount: Math.max(0, keptCount),
      newTotalCount: Math.max(0, keptCount) + addedValueCount,
    };
  }

  /**
   * Confirms with user before saving options that will change variants.
   * Returns true if user confirms or no confirmation needed, false if cancelled.
   */
  private async _confirmVariantRegeneration(): Promise<boolean> {
    const currentVariantCount = this._product?.variants.length ?? 0;
    const changes = this._classifyVariantChanges();

    if (changes.type === "none") return true;

    const options = this._formData.productOptions || [];
    const variantOptions = options.filter((o) => o.isVariant);

    // Surgical update — values added/removed within existing options
    if (changes.type === "surgical" && currentVariantCount > 0) {
      let content: string;
      let headline: string;
      let confirmLabel: string;
      let color: "warning" | "danger" | "positive" | undefined = "warning";

      if (changes.removedCount > 0 && changes.addedCount > 0) {
        headline = localizeTerm(this, "merchelloProducts_updateVariantsHeadline", "Update Variants");
        content = localizeTerm(
          this,
          "merchelloProducts_confirmUpdateVariantsBoth",
          "Removing %0% and creating %1% variants. Existing data for %2% unchanged variants will be preserved.",
          changes.removedCount,
          changes.addedCount,
          changes.keptCount,
        );
        confirmLabel = headline;
      } else if (changes.removedCount > 0) {
        headline = localizeTerm(this, "merchelloProducts_removeVariantsHeadline", "Remove Variants");
        content =
          changes.removedCount === 1
            ? localizeTerm(
                this,
                "merchelloProducts_confirmRemoveVariantSingle",
                "Removing option values will delete 1 variant. Existing data for %0% unchanged variants will be preserved (pricing, stock, images, SKUs).",
                changes.keptCount,
              )
            : localizeTerm(
                this,
                "merchelloProducts_confirmRemoveVariantsPlural",
                "Removing option values will delete %0% variants. Existing data for %1% unchanged variants will be preserved (pricing, stock, images, SKUs).",
                changes.removedCount,
                changes.keptCount,
              );
        confirmLabel = headline;
      } else {
        headline = localizeTerm(this, "merchelloProducts_addVariantsHeadline", "Add Variants");
        content =
          changes.addedCount === 1
            ? localizeTerm(
                this,
                "merchelloProducts_confirmAddVariantSingle",
                "1 new variant will be created. Existing data for %0% unchanged variants will be preserved.",
                changes.keptCount,
              )
            : localizeTerm(
                this,
                "merchelloProducts_confirmAddVariantsPlural",
                "%0% new variants will be created. Existing data for %1% unchanged variants will be preserved.",
                changes.addedCount,
                changes.keptCount,
              );
        confirmLabel = headline;
        color = "positive";
      }

      const modalContext = this.#modalManager?.open(this, UMB_CONFIRM_MODAL, {
        data: { headline, content, confirmLabel, color },
      });

      try {
        await modalContext?.onSubmit();
      } catch {
        return false;
      }
      if (!this.#isConnected) return false;
      return true;
    }

    // Full regeneration — variant options added/removed
    if (changes.type === "full" && currentVariantCount > 0 && variantOptions.length > 0) {
      const content =
        currentVariantCount === changes.newTotalCount
          ? localizeTerm(
              this,
              "merchelloProducts_confirmRegenerateSameCount",
              "This will regenerate all %0% variants. Variant-specific data (pricing, stock levels, images, SKUs) will need to be re-entered.",
              currentVariantCount,
            )
          : localizeTerm(
              this,
              "merchelloProducts_confirmRegenerateDiffCount",
              "Existing variants (%0%) will be replaced with %1% new variants. Variant-specific data (pricing, stock levels, images, SKUs) will need to be re-entered.",
              currentVariantCount,
              changes.newTotalCount,
            );

      const modalContext = this.#modalManager?.open(this, UMB_CONFIRM_MODAL, {
        data: {
          headline: localizeTerm(this, "merchelloProducts_regenerateVariantsHeadline", "Regenerate Variants"),
          content,
          confirmLabel: localizeTerm(this, "merchelloProducts_regenerate", "Regenerate"),
          color: "danger",
        },
      });

      try {
        await modalContext?.onSubmit();
      } catch {
        return false;
      }
      if (!this.#isConnected) return false;
      return true;
    }

    // Removing all variant options (collapse to single variant)
    if (currentVariantCount > 1 && variantOptions.length === 0) {
      const removedVariantCount = currentVariantCount - 1;
      const modalContext = this.#modalManager?.open(this, UMB_CONFIRM_MODAL, {
        data: {
          headline: localizeTerm(this, "merchelloProducts_removeVariantOptionsHeadline", "Remove Variant Options"),
          content: localizeTerm(
            this,
            "merchelloProducts_confirmCollapseVariants",
            "Removing all variant options will collapse this product to a single variant. Current variants: %0%. After save: 1 variant (default only). %1% will be deleted. Only the default variant will be kept.",
            currentVariantCount,
            removedVariantCount,
          ),
          confirmLabel: localizeTerm(this, "merchelloCommon_continue", "Continue"),
          color: "danger",
        },
      });

      try {
        await modalContext?.onSubmit();
      } catch {
        return false;
      }
      if (!this.#isConnected) return false;
      return true;
    }

    return true;
  }

  private async _saveOptions(): Promise<void> {
    if (!this._product?.id) return;

    // Confirm with user before potentially destructive operation
    const confirmed = await this._confirmVariantRegeneration();
    if (!confirmed) {
      // User cancelled - reload to revert form state
      this.#workspaceContext?.reload();
      return;
    }

    try {
      const options = (this._formData.productOptions || []).map((opt, index) => ({
        id: opt.id,
        name: opt.name,
        alias: opt.alias ?? undefined,
        sortOrder: index,
        optionTypeAlias: opt.optionTypeAlias ?? undefined,
        optionUiAlias: opt.optionUiAlias ?? undefined,
        isVariant: opt.isVariant,
        isMultiSelect: opt.isVariant ? false : (opt.isMultiSelect ?? true),
        isRequired: opt.isVariant ? false : (opt.isRequired ?? false),
        inputType: opt.isVariant ? 0 : (opt.inputType ?? 0),
        maxLength: opt.isVariant ? null : (opt.maxLength ?? null),
        validationRegex: opt.isVariant ? null : (opt.validationRegex ?? null),
        allowedFileExtensions: opt.isVariant ? null : (opt.allowedFileExtensions ?? null),
        maxFileSizeBytes: opt.isVariant ? null : (opt.maxFileSizeBytes ?? null),
        values: opt.values.map((val, valIndex) => ({
          id: val.id,
          name: val.name,
          sortOrder: valIndex,
          hexValue: val.hexValue ?? undefined,
          mediaKey: val.mediaKey ?? undefined,
          priceAdjustment: val.priceAdjustment,
          costAdjustment: val.costAdjustment,
          skuSuffix: val.skuSuffix ?? undefined,
          weightKg: val.weightKg ?? undefined,
        })),
      }));

      // Classify changes for conditional notifications
      const changes = this._classifyVariantChanges();
      const variantMessage =
        changes.type === "full"
          ? localizeTerm(this, "merchelloProducts_variantsWillBeRegenerated", "Variants will be regenerated")
          : changes.type === "surgical"
            ? localizeTerm(this, "merchelloProducts_variantsWillBeUpdated", "Variants will be updated")
            : "";

      this.#notificationContext?.peek("default", {
        data: { headline: localizeTerm(this, "merchelloProducts_savingOptions", "Saving options..."), message: variantMessage },
      });

      const { data, error } = await MerchelloApi.saveProductOptions(this._product.id, options);

      // Prevent state updates if component was disconnected during async operation
      if (!this.#isConnected) return;

      if (!error && data) {
        this._formData = { ...this._formData, productOptions: data };
        this.#optionSorter.setModel(data);
        const successMessage =
          changes.type === "full"
            ? localizeTerm(this, "merchelloProducts_variantsRegenerated", "Variants have been regenerated")
            : changes.type === "surgical"
              ? localizeTerm(this, "merchelloProducts_variantsUpdatedSuccessfully", "Variants updated successfully")
              : "";
        this.#notificationContext?.peek("positive", {
          data: { headline: localizeTerm(this, "merchelloProducts_optionsSaved", "Options saved"), message: successMessage },
        });
        this.#workspaceContext?.reload();
      } else if (error) {
        this._errorMessage = localizeTerm(
          this,
          "merchelloProducts_failedToSaveOptionsMessage",
          "Failed to save options: %0%",
          error.message,
        );
        this.#notificationContext?.peek("danger", {
          data: {
            headline: localizeTerm(this, "merchelloProducts_failedToSaveOptions", "Failed to save options"),
            message: error.message,
          },
        });
      }
    } catch (error) {
      if (!this.#isConnected) return;
      this._errorMessage =
        error instanceof Error
          ? error.message
          : localizeTerm(this, "merchelloProducts_failedToSaveOptions", "Failed to save options");
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(this, "merchelloStatus_error", "Error"),
          message: localizeTerm(this, "merchelloProducts_unexpectedError", "An unexpected error occurred"),
        },
      });
    }
  }

  /**
   * Renders the Filters tab for assigning filters to the product.
   * Uses the shared product-filters component for both single-variant and multi-variant products.
   */
  private _renderFiltersTab(): unknown {
    const isNew = this.#workspaceContext?.isNew ?? true;
    const variantCount = this._product?.variants.length ?? 1;
    const canWriteCatalog = this.#permissions.has(MERCHELLO_PERMISSIONS.catalogWrite);

    return html`
      <div class="tab-content">
        ${this._filtersLoadError
          ? html`
              <div class="error-banner" role="alert">
                <uui-icon name="icon-alert"></uui-icon>
                <span>${this._filtersLoadError}</span>
                <uui-button
                  compact
                  look="secondary"
                  label=${localizeTerm(this, "merchelloCommon_retry", "Retry")}
                  @click=${() => void this._loadAssignedFilters()}>
                  ${localizeTerm(this, "merchelloCommon_retry", "Retry")}
                </uui-button>
              </div>
            `
          : nothing}
        <merchello-product-filters
          .filterGroups=${this._filterGroups}
          .assignedFilterIds=${this._assignedFilterIds}
          .variantCount=${variantCount}
          .filterVariantCounts=${this._filterVariantCounts}
          .pendingAddFilterIds=${this._pendingAddFilterIds}
          .pendingRemoveFilterIds=${this._pendingRemoveFilterIds}
          .isNewProduct=${isNew}
          ?readonly=${!canWriteCatalog}
          @filters-change=${this._handleFiltersChange}
          @batch-filters-change=${this._handleBatchFiltersChange}>
        </merchello-product-filters>
      </div>
    `;
  }

  /** Handles filter selection changes from the shared component (single-variant mode) */
  private _handleFiltersChange(e: CustomEvent<FiltersChangeDetail>): void {
    this._assignedFilterIds = e.detail.filterIds;
  }

  /** Handles batch filter delta changes from the shared component (multi-variant mode) */
  private _handleBatchFiltersChange(e: CustomEvent<BatchFiltersChangeDetail>): void {
    this._pendingAddFilterIds = e.detail.addFilterIds;
    this._pendingRemoveFilterIds = e.detail.removeFilterIds;
  }

  /**
   * Checks if filter assignments have changed
   */
  private _hasFilterChanges(): boolean {
    if (!this._isSingleVariant()) {
      return this._pendingAddFilterIds.length > 0 || this._pendingRemoveFilterIds.length > 0;
    }
    if (this._assignedFilterIds.length !== this._originalAssignedFilterIds.length) return true;
    const sortedCurrent = [...this._assignedFilterIds].sort();
    const sortedOriginal = [...this._originalAssignedFilterIds].sort();
    return sortedCurrent.some((id, index) => id !== sortedOriginal[index]);
  }

  /**
   * Saves filter assignments for single-variant products or batch-applies deltas across all variants.
   * Returns false if saving fails so the caller preserves staged pending deltas and skips the success toast.
   */
  private async _saveFilterAssignments(): Promise<boolean> {
    if (!this._product || !this._hasFilterChanges()) return true;

    if (this._isSingleVariant()) {
      const variantId = this._product.variants[0]?.id;
      if (!variantId) return true;

      const { error } = await MerchelloApi.assignFiltersToProduct(variantId, this._assignedFilterIds);

      if (error) {
        this.#notificationContext?.peek("danger", {
          data: {
            headline: localizeTerm(this, "merchelloProducts_failedToSaveFilters", "Failed to save filters"),
            message: error.message,
          },
        });
        return false;
      }

      this._originalAssignedFilterIds = [...this._assignedFilterIds];
      return true;
    }

    const { data, error } = await MerchelloApi.batchUpdateProductRootFilters(this._product.id, {
      addFilterIds: this._pendingAddFilterIds,
      removeFilterIds: this._pendingRemoveFilterIds,
    });

    if (error) {
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(this, "merchelloProducts_failedToSaveFilters", "Failed to save filters"),
          message: error.message,
        },
      });
      return false;
    }

    if (data) {
      const counts: Record<string, number> = {};
      for (const assignment of data.filterAssignments) {
        counts[assignment.filterId] = assignment.assignedVariantCount;
      }
      this._filterVariantCounts = counts;
    }
    this._pendingAddFilterIds = [];
    this._pendingRemoveFilterIds = [];
    return true;
  }

  /**
   * Handles router slot initialization
   */
  private _onRouterInit(event: UmbRouterSlotInitEvent): void {
    this._routerPath = event.target.absoluteRouterPath;
  }

  /**
   * Handles router slot path changes
   */
  private _onRouterChange(event: UmbRouterSlotChangeEvent): void {
    this._activePath = event.target.localActiveViewPath || "";
  }

  override render() {
    if (this._isLoading) {
      return html`
        <umb-body-layout header-fit-height>
          <div class="loading">
            <uui-loader></uui-loader>
          </div>
        </umb-body-layout>
      `;
    }

    const isNew = this.#workspaceContext?.isNew ?? true;
    const activeTab = this._getActiveTab();

    if (activeTab !== "options") {
      this.#optionSorter.disable();
    }

    const productNameLabel = localizeTerm(this, "merchelloProducts_productName", "Product Name");
    const saveButtonLabel = this._isSaving
      ? localizeTerm(this, "merchelloCommon_saving", "Saving...")
      : isNew
        ? localizeTerm(this, "merchelloProducts_createProduct", "Create Product")
        : localizeTerm(this, "merchelloCommon_saveChanges", "Save changes");

    return html`
      <umb-body-layout header-fit-height main-no-padding>
        <!-- Header: back button + icon + name input -->
        <uui-button
          slot="header"
          compact
          href=${getProductsListHref()}
          label=${localizeTerm(this, "merchelloCommon_back", "Back")}
          class="back-button">
          <uui-icon name="icon-arrow-left"></uui-icon>
        </uui-button>

        <div id="header" slot="header">
          <umb-icon name="icon-box"></umb-icon>
          <uui-input
            id="name-input"
            label=${productNameLabel}
            .value=${this._formData.rootName || ""}
            @input=${(e: Event) => this._handleInputChange("rootName", (e.target as HTMLInputElement).value)}
            placeholder=${isNew
              ? localizeTerm(this, "merchelloProducts_enterProductNamePlaceholder", "Enter product name...")
              : productNameLabel}
            ?invalid=${!!this._fieldErrors.rootName}
            aria-label=${productNameLabel}
            aria-required="true">
          </uui-input>
          ${!isNew ? html`
            <merchello-editing-presence
              entity-key=${"product:" + this._product?.id}
            ></merchello-editing-presence>
            <merchello-actions-dropdown
              category="productRoot"
              .productRootId=${this._product?.id}
            ></merchello-actions-dropdown>
          ` : nothing}
        </div>

        <!-- Inner body layout for tabs + content -->
        <umb-body-layout header-fit-height header-no-padding>
          ${this._renderTabs()}

          <umb-router-slot
            .routes=${this._routes}
            @init=${this._onRouterInit}
            @change=${this._onRouterChange}>
          </umb-router-slot>

          ${this._errorMessage
            ? html`
                <div class="global-error-container">
                  <uui-box class="error-box">
                    <div class="error-message" role="alert">
                      <uui-icon name="icon-alert"></uui-icon>
                      <span>${this._errorMessage}</span>
                    </div>
                  </uui-box>
                </div>
              `
            : nothing}

          ${activeTab === "details" ? this._renderDetailsTab() : nothing}
          ${activeTab === "basic-info" && this._isSingleVariant() ? this._renderBasicInfoTab() : nothing}
          ${activeTab === "media" ? this._renderMediaTab() : nothing}
          ${activeTab === "shipping" ? this._renderShippingTab() : nothing}
          ${activeTab === "seo" ? this._renderSeoTab() : nothing}
          ${activeTab === "feed" ? this._renderShoppingFeedTab() : nothing}
          ${activeTab === "stock" && this._isSingleVariant() && !this._formData.isDigitalProduct ? this._renderStockTab() : nothing}
          ${activeTab === "variants" ? this._renderVariantsTab() : nothing}
          ${activeTab === "options" ? this._renderOptionsTab() : nothing}
          ${activeTab === "filters" ? this._renderFiltersTab() : nothing}
          ${this._isContentTab(activeTab) ? this._renderContentTab(activeTab) : nothing}
        </umb-body-layout>

        <!-- Footer with delete + save buttons -->
        ${this.#permissions.has(MERCHELLO_PERMISSIONS.catalogWrite) ||
        (!isNew && this.#permissions.has(MERCHELLO_PERMISSIONS.catalogDelete))
          ? html`
              <umb-footer-layout slot="footer">
                ${!isNew && this.#permissions.has(MERCHELLO_PERMISSIONS.catalogWrite)
                  ? html`
                      <uui-button
                        slot="actions"
                        look="secondary"
                        @click=${this._handleCloneProduct}
                        ?disabled=${this._isDeleting || this._isSaving}
                        label=${localizeTerm(this, "merchelloProducts_clone", "Clone")}>
                        <uui-icon name="icon-documents"></uui-icon>
                        ${localizeTerm(this, "merchelloProducts_clone", "Clone")}
                      </uui-button>
                    `
                  : nothing}
                ${!isNew && this.#permissions.has(MERCHELLO_PERMISSIONS.catalogDelete)
                  ? html`
                      <uui-button
                        slot="actions"
                        look="secondary"
                        color="danger"
                        @click=${this._handleDeleteProduct}
                        ?disabled=${this._isDeleting || this._isSaving}
                        label=${this._isDeleting
                          ? localizeTerm(this, "merchelloCommon_deleting", "Deleting...")
                          : localizeTerm(this, "merchelloProducts_deleteProductHeadline", "Delete Product")}>
                        <uui-icon name="icon-trash"></uui-icon>
                        ${this._isDeleting
                          ? localizeTerm(this, "merchelloCommon_deleting", "Deleting...")
                          : localizeTerm(this, "merchelloCommon_delete", "Delete")}
                      </uui-button>
                    `
                  : nothing}
                ${this.#permissions.has(MERCHELLO_PERMISSIONS.catalogWrite)
                  ? html`
                      <uui-button
                        slot="actions"
                        look="primary"
                        color="positive"
                        @click=${this._handleSave}
                        ?disabled=${this._isSaving || this._isDeleting}
                        label=${saveButtonLabel}>
                        ${saveButtonLabel}
                      </uui-button>
                    `
                  : nothing}
              </umb-footer-layout>
            `
          : nothing}
      </umb-body-layout>
    `;
  }

  static override readonly styles = [
    badgeStyles,
    merchelloTableStyles,
    css`
      :host {
        display: block;
        width: 100%;
        height: 100%;
        --uui-tab-background: var(--uui-color-surface);
      }

      .global-error-container {
        padding: var(--uui-size-layout-1) var(--uui-size-layout-1) 0;
      }

      /* Header layout */
      #header {
        display: flex;
        align-items: center;
        gap: var(--uui-size-space-3);
        flex: 1;
        padding: var(--uui-size-space-4) 0;
      }

      #header umb-icon {
        font-size: 24px;
        color: var(--uui-color-text-alt);
      }

      #name-input {
        flex: 1 1 auto;
        --uui-input-border-color: transparent;
        --uui-input-background-color: transparent;
        font-size: var(--uui-type-h5-size);
        font-weight: 700;
      }

      #name-input:hover,
      #name-input:focus-within {
        --uui-input-border-color: var(--uui-color-border);
        --uui-input-background-color: var(--uui-color-surface);
      }

      .back-button {
        margin-inline-end: var(--uui-size-space-2);
      }

      /* Loading state */
      .loading {
        display: flex;
        justify-content: center;
        align-items: center;
        min-height: 400px;
      }

      /* Tab styling - Umbraco pattern */
      uui-tab-group {
        --uui-tab-divider: var(--uui-color-border);
        width: 100%;
      }

      /* Fix badge overflow on tabs */
      uui-tab {
        overflow: visible;
      }

      uui-tab::part(button) {
        overflow: visible;
      }

      /* Element Type tabs (rendered after Merchello tabs) */
      uui-tab.merchello-tab--last {
        border-inline-end: none !important;
      }

      uui-tab.element-type-tab--first {
        position: relative;
        margin-inline-start: 0;
        z-index: 1;
      }

      /* Section divider between Merchello tabs and Element Type tabs */
      uui-tab.element-type-tab--first::before {
        content: "";
        position: absolute;
        left: -1px;
        top: 6px;
        bottom: 6px;
        width: 2px;
        background: repeating-linear-gradient(
          to bottom,
          var(--uui-color-border-emphasis, var(--uui-color-divider-standalone, var(--uui-color-border-standalone))) 0 2px,
          transparent 2px 5px
        );
        pointer-events: none;
        z-index: 2;
      }

      uui-tab.element-type-tab--first::part(button) {
        padding-inline-start: var(--uui-size-space-2);
      }

      uui-tab.element-type-tab--first::part(button)::before {
        content: "CONTENT";
        font-size: var(--uui-type-small-size);
        color: var(--uui-color-text-alt);
        text-transform: uppercase;
        letter-spacing: 0.5px;
        font-weight: 600;
        margin-inline-end: var(--uui-size-space-2);
      }

      /* Hide router slot as we render content inline */
      umb-router-slot {
        display: none;
      }

      /* Box styling - Umbraco pattern */
      uui-box {
        --uui-box-default-padding: var(--uui-size-space-5);
      }

      /* Property adjustments */
      umb-property:first-child {
        padding-top: 0;
      }

      umb-property:last-child {
        padding-bottom: 0;
      }

      umb-property uui-select,
      umb-property uui-input,
      umb-property uui-textarea,
      umb-property-layout uui-select,
      umb-property-layout uui-input,
      umb-property-layout uui-textarea {
        width: 100%;
      }

      .view-select-editor {
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-2);
      }

      .tab-warning-badge {
        --uui-color-warning: var(--merchello-color-warning-status-background, #8a6500);
        --uui-color-warning-contrast: #fff;
      }

      /* Tab content */
      .tab-content {
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-5);
      }

      .warehouse-setup-warning-banner {
        display: flex;
        gap: var(--uui-size-space-3);
        padding: var(--uui-size-space-3);
        margin-top: var(--uui-size-space-3);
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
        color: var(--uui-color-text);
      }

      .field-error-message {
        color: var(--uui-color-danger);
        display: block;
        font-size: var(--uui-type-small-size);
        margin-top: var(--uui-size-space-1);
      }

      .hint {
        font-size: 0.875rem;
        color: var(--uui-color-text-alt);
        margin: 0;
      }

      /* Info and error banners */
      .error-box {
        background: color-mix(in srgb, var(--uui-color-danger) 10%, var(--uui-color-surface));
        border-inline-start: 4px solid var(--uui-color-danger);
      }

      .info-banner {
        background: var(--uui-color-surface);
        border-inline-start: 3px solid var(--uui-color-selected);
      }

      .info-banner.warning {
        background: color-mix(in srgb, var(--uui-color-warning) 14%, var(--uui-color-surface));
        border-inline-start: 4px solid var(--merchello-color-warning-status-background, #8a6500);
      }

      .info-banner.warning uui-icon {
        color: var(--merchello-color-warning-status-background, #8a6500);
      }

      .info-content {
        display: flex;
        gap: var(--uui-size-space-3);
        padding: var(--uui-size-space-3);
      }

      .info-content uui-icon {
        font-size: 24px;
        flex-shrink: 0;
      }

      .info-content strong {
        display: block;
        margin-bottom: var(--uui-size-space-1);
      }

      .info-content p {
        margin: 0;
        color: var(--uui-color-text-alt);
      }

      .error-message {
        display: flex;
        align-items: center;
        gap: var(--uui-size-space-2);
        color: var(--uui-color-danger);
        padding: var(--uui-size-space-3);
      }

      /* Section headers */
      .section-header {
        display: flex;
        justify-content: space-between;
        align-items: flex-start;
        gap: var(--uui-size-space-3);
        margin-bottom: var(--uui-size-space-3);
      }

      .section-header h3 {
        margin: 0;
        font-size: 1.25rem;
      }

      .section-header uui-button uui-icon {
        margin-inline-end: var(--uui-size-space-1);
      }

      .option-count {
        font-size: 0.875rem;
        font-weight: normal;
        color: var(--uui-color-text-alt);
        margin-inline-start: var(--uui-size-space-2);
      }

      .section-description {
        color: var(--uui-color-text-alt);
        margin: var(--uui-size-space-2) 0;
      }

      /* Table styles */
      .table-container {
        overflow-x: auto;
      }

      .data-table {
        width: 100%;
      }

      .data-table uui-table-row.clickable {
        cursor: pointer;
      }

      .data-table uui-table-row.clickable:hover {
        background: var(--uui-color-surface-emphasis);
      }

      .data-table uui-table-row.clickable:focus-visible {
        outline: 2px solid var(--uui-color-interactive);
        outline-offset: -2px;
      }

      .variants-header-actions {
        display: flex;
        align-items: center;
        gap: var(--uui-size-space-3);
        flex-wrap: wrap;
      }

      .variants-header-actions uui-input {
        width: 240px;
      }

      .data-table uui-table-cell:first-child,
      .data-table uui-table-head-cell:first-child {
        width: 56px;
      }

      .variant-name-cell {
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-1);
      }

      .variant-link {
        font-weight: 500;
        color: var(--uui-color-interactive);
        text-decoration: none;
      }

      .variant-link:hover {
        text-decoration: underline;
        color: var(--uui-color-interactive-emphasis);
      }

      .variant-options-text {
        font-size: 0.8125rem;
        color: var(--uui-color-text-alt);
      }

      /* Options */
      .options-list {
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-3);
      }

      .option-card {
        background: var(--uui-color-surface);
        --uui-box-default-padding: 0;
      }

      .option-card.--umb-sorter-placeholder {
        opacity: 0.3;
      }

      .option-drag-handle {
        cursor: grab;
        color: var(--uui-color-text-alt);
        flex-shrink: 0;
      }

      .option-drag-handle:active {
        cursor: grabbing;
      }

      .option-header {
        display: flex;
        justify-content: space-between;
        align-items: center;
        gap: var(--uui-size-space-3);
        padding: var(--uui-size-space-4);
        border-bottom: 1px solid var(--uui-color-border);
      }

      .option-info {
        display: flex;
        align-items: center;
        gap: var(--uui-size-space-2);
        flex-wrap: wrap;
        flex: 1;
        min-width: 0;
      }

      .option-actions {
        display: flex;
        gap: var(--uui-size-space-2);
        flex-shrink: 0;
      }

      .option-values {
        display: flex;
        flex-wrap: wrap;
        gap: var(--uui-size-space-2);
        padding: var(--uui-size-space-4);
        min-height: 44px;
        align-items: center;
      }

      .option-value-chip {
        display: flex;
        align-items: center;
        gap: var(--uui-size-space-1);
        padding: var(--uui-size-space-2) var(--uui-size-space-3);
        background: var(--uui-color-surface-alt);
        border-radius: var(--uui-border-radius);
        font-size: 0.875rem;
      }

      .color-swatch {
        width: 16px;
        height: 16px;
        border-radius: 50%;
        border: 1px solid var(--uui-color-border);
      }

      .adjustments {
        display: flex;
        align-items: center;
        gap: var(--uui-size-space-1);
        font-size: 0.8125rem;
      }

      .price-adjustment {
        font-weight: 600;
        color: var(--uui-color-positive);
      }

      .cost-adjustment {
        font-weight: 500;
        color: var(--uui-color-text-alt);
        font-style: italic;
      }

      .adjustment-separator {
        color: var(--uui-color-border-standalone);
      }

      /* Empty state for options */
      .empty-state {
        text-align: center;
        padding: var(--uui-size-space-6);
        color: var(--uui-color-text-alt);
      }

      .empty-state uui-icon {
        font-size: 48px;
        opacity: 0.5;
        margin-bottom: var(--uui-size-space-3);
      }

      .empty-state p {
        margin: var(--uui-size-space-2) 0;
      }

      .empty-state strong {
        color: var(--uui-color-text);
      }

      /* Google Search Preview - Updated 2024/2025 styling */
      .google-preview {
        font-family: Arial, sans-serif;
        max-width: 600px;
        padding: var(--uui-size-space-4);
        background: #fff;
        border: 1px solid var(--uui-color-border);
        border-radius: var(--uui-border-radius);
      }

      .google-preview-header {
        display: flex;
        align-items: center;
        gap: 12px;
        margin-bottom: 4px;
      }

      .google-preview-favicon {
        width: 28px;
        height: 28px;
        border-radius: 50%;
        background: #f1f3f4;
        display: flex;
        align-items: center;
        justify-content: center;
        flex-shrink: 0;
      }

      .google-preview-favicon uui-icon {
        font-size: 16px;
        color: #5f6368;
      }

      .google-preview-site {
        display: flex;
        flex-direction: column;
        min-width: 0;
      }

      .google-preview-site-name {
        font-size: 14px;
        color: #202124;
        line-height: 1.3;
      }

      .google-preview-url {
        font-size: 12px;
        color: #4d5156;
        line-height: 1.3;
        white-space: nowrap;
        overflow: hidden;
        text-overflow: ellipsis;
      }

      .google-preview-title {
        font-size: 20px;
        color: #1a0dab;
        line-height: 1.3;
        margin-bottom: 4px;
        word-wrap: break-word;
      }

      .google-preview-title:hover {
        text-decoration: underline;
        cursor: pointer;
      }

      .google-preview-description {
        font-size: 14px;
        color: #4d5156;
        line-height: 1.58;
        word-wrap: break-word;
      }

      .google-preview-stats {
        display: flex;
        gap: var(--uui-size-space-4);
        margin-top: var(--uui-size-space-3);
        font-size: 12px;
        flex-wrap: wrap;
      }

      .google-preview-stats .stat-ok {
        color: var(--uui-color-positive);
      }

      .google-preview-stats .stat-warning {
        color: var(--merchello-color-warning-status-background, #8a6500);
      }

      /* Element Type content styling */
      merchello-product-element-properties umb-property {
        --umb-property-layout-description-display: none;
      }

      /* Vendor & Tags editor */
      .native-text-input {
        width: 100%;
        max-width: 420px;
        height: 36px;
        padding: 0 var(--uui-size-space-3);
        border: 1px solid var(--uui-color-border);
        border-radius: var(--uui-border-radius);
        background: var(--uui-color-surface);
        color: var(--uui-color-text);
        font: inherit;
        box-sizing: border-box;
      }

      .tags-editor {
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-2);
      }

      .tags-input-row {
        display: flex;
        align-items: center;
        gap: var(--uui-size-space-2);
        max-width: 420px;
      }

      .tags-input-row .native-text-input {
        flex: 1;
      }

      .tags-chip-list {
        display: flex;
        flex-wrap: wrap;
        gap: var(--uui-size-space-2);
      }

      .product-tag-chip {
        display: inline-flex;
        align-items: center;
        gap: 6px;
        padding: 3px 10px;
        border-radius: 999px;
        background: var(--uui-color-surface-alt);
        border: 1px solid var(--uui-color-border);
        font-size: 0.8125rem;
        font-weight: 500;
      }

      .product-tag-chip button {
        border: none;
        background: none;
        color: var(--uui-color-text-alt);
        cursor: pointer;
        font-size: 1rem;
        line-height: 1;
        padding: 0;
      }

      .product-tag-chip button:hover {
        color: var(--uui-color-danger);
      }

      /* Inline variant grid editor */
      .inline-save-bar {
        display: flex;
        align-items: center;
        justify-content: space-between;
        gap: var(--uui-size-space-3);
        padding: var(--uui-size-space-3) var(--uui-size-space-4);
        margin-bottom: var(--uui-size-space-3);
        border-radius: var(--uui-border-radius);
        background: color-mix(in srgb, var(--uui-color-selected) 10%, var(--uui-color-surface));
        border: 1px solid var(--uui-color-selected);
        font-size: var(--uui-type-small-size);
      }

      .inline-save-actions {
        display: flex;
        gap: var(--uui-size-space-2);
      }

      .inline-dirty-row {
        background: color-mix(in srgb, var(--uui-color-selected) 6%, var(--uui-color-surface));
      }

      .inline-grid-input {
        max-width: 100%;
      }

      .inline-sku-input {
        width: 145px;
      }

      .inline-num-input {
        width: 105px;
      }

      .inline-stock-input {
        width: 86px;
      }

      .inline-stock-cell {
        display: flex;
        align-items: center;
        gap: var(--uui-size-space-2);
      }

      .inline-stock-hint {
        font-size: 0.75rem;
        color: var(--uui-color-text-alt);
        white-space: nowrap;
      }

      .inline-field-wrap {
        display: inline-flex;
        flex-direction: column;
        align-items: flex-end;
        gap: 2px;
      }

      .inline-currency-prefix {
        padding-inline-start: var(--uui-size-space-2);
        color: var(--uui-color-text-alt);
        font-size: 0.8125rem;
        font-weight: 600;
      }

      .inline-field-error,
      .inline-row-error {
        font-size: 0.75rem;
        color: var(--uui-color-danger-standalone, #b91c1c);
        white-space: normal;
      }

      .inline-error-row {
        background: color-mix(in srgb, var(--uui-color-danger) 6%, var(--uui-color-surface));
      }

      .tag-feedback {
        font-size: 0.75rem;
        color: var(--merchello-color-warning-status-background, #8a6500);
      }

      .readonly-empty {
        color: var(--uui-color-text-alt);
      }

      .schedule-date-row {
        display: flex;
        align-items: center;
        gap: var(--uui-size-space-2);
      }

      .schedule-date-row uui-input {
        flex: 1;
        min-width: 0;
      }

      .subscription-callout {
        display: flex;
        align-items: flex-start;
        gap: var(--uui-size-space-2);
        padding: var(--uui-size-space-3);
        margin-bottom: var(--uui-size-space-4);
        border: 1px solid var(--uui-color-border);
        border-inline-start: 4px solid var(--uui-color-interactive);
        border-radius: var(--uui-border-radius);
        background: var(--uui-color-surface-alt);
        font-size: var(--uui-type-small-size);
        color: var(--uui-color-text-alt);
      }

      .subscription-callout uui-icon {
        color: var(--uui-color-interactive);
        flex-shrink: 0;
        margin-top: 2px;
      }

      .advanced-disclosure {
        margin-top: var(--uui-size-space-4);
        border: 1px solid var(--uui-color-border);
        border-radius: var(--uui-border-radius);
        padding: var(--uui-size-space-3) var(--uui-size-space-4);
        background: var(--uui-color-surface-alt);
      }

      .advanced-disclosure summary {
        cursor: pointer;
        font-weight: 600;
        font-size: var(--uui-type-small-size);
        color: var(--uui-color-text);
      }

      .advanced-disclosure-body {
        margin-top: var(--uui-size-space-4);
      }

    `,
  ];
}

export default MerchelloProductDetailElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-product-detail": MerchelloProductDetailElement;
  }
}

