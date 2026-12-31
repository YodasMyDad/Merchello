import { html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbModalBaseElement } from "@umbraco-cms/backoffice/modal";
import { umbFocus } from "@umbraco-cms/backoffice/lit-element";
import type { ProductPickerModalData, ProductPickerModalValue } from "@shared/product-picker/product-picker-modal.token.js";
import type {
  ProductPickerSelection,
  PickerProductRoot,
  PickerVariant,
  PickerViewState,
  PendingAddonSelection,
  PendingShippingSelection,
  ShippingOptionForPicker,
  SelectedAddon,
  PickerAddonOption,
} from "@shared/product-picker/product-picker.types.js";
import type { ProductListItemDto, ProductListParams, ProductRootDetailDto } from "@products/types/product.types.js";
import { MerchelloApi } from "@api/merchello-api.js";
import { getCurrencyCode, getCurrencySymbol } from "@api/store-settings.js";
import { getVariantImageUrl, buildOptionValuesDisplay, formatPrice } from "@shared/product-picker/product-picker.types.js";
import "@shared/product-picker/product-picker-list.element.js";
import { modalLayoutStyles } from "@shared/styles/modal-layout.styles.js";
import { localizeTerm } from "@localization/utils/localize.js";

@customElement("merchello-product-picker-modal")
export class MerchelloProductPickerModalElement extends UmbModalBaseElement<
  ProductPickerModalData,
  ProductPickerModalValue
> {
  // Search & pagination state
  @state() private _searchTerm = "";
  @state() private _page = 1;
  @state() private _pageSize = 20;
  @state() private _totalPages = 0;
  @state() private _isLoading = true;
  @state() private _errorMessage: string | null = null;

  // Product data
  @state() private _productRoots: PickerProductRoot[] = [];

  // Selection state (variant ID -> selection data)
  @state() private _selections: Map<string, ProductPickerSelection> = new Map();

  // Root selection state (root ID -> root data) - used when selectRoots = true
  @state() private _selectedRoots: Map<string, PickerProductRoot> = new Map();

  // View state for multi-step flow
  @state() private _viewState: PickerViewState = "product-selection";
  @state() private _pendingAddonSelection: PendingAddonSelection | null = null;
  @state() private _selectedAddons: Map<string, SelectedAddon[]> = new Map(); // optionId -> selected add-ons

  // Shipping selection state
  @state() private _pendingShippingSelection: PendingShippingSelection | null = null;
  @state() private _selectedShippingOptionId: string | null = null;

  // Cache product detail for add-on options
  private _productDetailCache: Map<string, ProductRootDetailDto> = new Map();

  private _searchDebounceTimer: ReturnType<typeof setTimeout> | null = null;
  private _addonPreviewDebounceTimer: ReturnType<typeof setTimeout> | null = null;
  private _loadProductsRequestId = 0;
  private _addonPreviewRequestId = 0;
  private _shippingRequestId = 0;

  // Addon price preview (from backend API - single source of truth)
  @state() private _addonPricePreview: { basePrice: number; addonsTotal: number; totalPrice: number } | null = null;
  @state() private _isLoadingAddonPreview = false;
  @state() private _addonPreviewError: string | null = null;

  override connectedCallback(): void {
    super.connectedCallback();
    this._loadProducts();
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    if (this._searchDebounceTimer) {
      clearTimeout(this._searchDebounceTimer);
    }
    if (this._addonPreviewDebounceTimer) {
      clearTimeout(this._addonPreviewDebounceTimer);
    }
  }

  private get _config() {
    return this.data?.config;
  }

  private get _currencySymbol(): string {
    return this._config?.currencySymbol || getCurrencySymbol();
  }

  private get _currencyCode(): string {
    return this._config?.currencyCode || getCurrencyCode();
  }

  private get _excludeProductIds(): string[] {
    return this._config?.excludeProductIds ?? [];
  }

  private get _showAddons(): boolean {
    return this._config?.showAddons !== false; // Default true
  }

  private get _showImages(): boolean {
    return this._config?.showImages !== false; // Default true
  }

  private get _isPropertyEditorMode(): boolean {
    return this._config?.propertyEditorMode === true;
  }

  private get _maxItems(): number {
    return this._config?.maxItems ?? Infinity;
  }

  private get _selectRoots(): boolean {
    return this._config?.selectRoots === true;
  }

  // ============================================
  // Data Loading
  // ============================================

  private async _loadProducts(): Promise<void> {
    const requestId = ++this._loadProductsRequestId;
    this._isLoading = true;
    this._errorMessage = null;

    const params: ProductListParams = {
      page: this._page,
      pageSize: this._pageSize,
      sortBy: "name",
      sortDir: "asc",
    };

    if (this._searchTerm.trim()) {
      params.search = this._searchTerm.trim();
    }
    if (this._config?.productTypeId) {
      params.productTypeId = this._config.productTypeId;
    }
    if (this._config?.productTypeIds && this._config.productTypeIds.length > 0) {
      params.productTypeIds = this._config.productTypeIds;
    }
    if (this._config?.collectionId) {
      params.collectionId = this._config.collectionId;
    }
    if (this._config?.collectionIds && this._config.collectionIds.length > 0) {
      params.collectionIds = this._config.collectionIds;
    }
    if (this._config?.filterValueIds && this._config.filterValueIds.length > 0) {
      params.filterValueIds = this._config.filterValueIds;
    }
    if (this._config?.ignoreStoreCatalogFilter) {
      params.ignoreStoreCatalogFilter = true;
    }

    const { data, error } = await MerchelloApi.getProducts(params);

    if (!this.isConnected || requestId !== this._loadProductsRequestId) {
      return;
    }

    if (error) {
      this._errorMessage = error.message;
      this._isLoading = false;
      return;
    }

    if (data) {
      // In root-selection mode, excludeProductIds contains root IDs;
      // in variant-selection mode, exclusion is applied at the variant level when expanding.
      const excludeSet = new Set(this._excludeProductIds);
      const items = this._selectRoots && excludeSet.size > 0
        ? data.items.filter((item) => !excludeSet.has(item.productRootId))
        : data.items;
      this._productRoots = items.map((item) => this._mapToPickerRoot(item));
      this._totalPages = data.totalPages;
    }

    this._isLoading = false;
  }

  private _mapToPickerRoot(item: ProductListItemDto): PickerProductRoot {
    const isDigital = item.isDigitalProduct;
    return {
      id: item.productRootId,
      rootName: item.rootName,
      imageUrl: item.imageUrl,
      variantCount: item.variantCount,
      minPrice: item.minPrice,
      maxPrice: item.maxPrice,
      // Stock is calculated when variants are loaded
      totalStock: 0,
      stockStatus: isDigital ? "Untracked" : "InStock",
      stockStatusLabel: isDigital ? localizeTerm(this, "merchelloShared_digital", "Digital") : "",
      stockStatusCssClass: isDigital ? "badge-default" : "",
      isDigitalProduct: isDigital,
      isExpanded: false,
      variantsLoaded: false,
      variants: [],
    };
  }

  private async _loadVariantsForRoot(rootId: string): Promise<void> {
    if (!this._productRoots.some((r) => r.id === rootId)) return;

    const { data, error } = await MerchelloApi.getProductDetail(rootId);
    if (!this.isConnected || error || !data) {
      return;
    }

    // Cache the product detail for add-on option access
    this._productDetailCache.set(rootId, data);

    // Filter excluded variants at the variant level
    const excludeSet = new Set(this._excludeProductIds);
    const eligibleVariants = excludeSet.size > 0
      ? data.variants.filter((v) => !excludeSet.has(v.id))
      : data.variants;

    // Hide root when all its variants are excluded
    if (eligibleVariants.length === 0 && data.variants.length > 0 && excludeSet.size > 0) {
      this._productRoots = this._productRoots.filter((root) => root.id !== rootId);
      return;
    }

    // Map variants with eligibility check
    const variants = await Promise.all(
      eligibleVariants.map(async (v) => this._mapToPickerVariant(v, data))
    );

    if (!this.isConnected) {
      return;
    }

    // Use backend-calculated aggregate stock (single source of truth)
    const totalStock = eligibleVariants.reduce((sum, v) => sum + v.totalStock, 0);
    const stockStatus = data.aggregateStockStatus as PickerProductRoot["stockStatus"];
    const stockStatusLabel = data.aggregateStockStatusLabel ?? "";
    const stockStatusCssClass = data.aggregateStockStatusCssClass ?? "";

    // Update the root matching by ID (never by stale array index)
    this._productRoots = this._productRoots.map((root) =>
      root.id === rootId
        ? {
            ...root,
            variantCount: eligibleVariants.length,
            variants,
            variantsLoaded: true,
            totalStock,
            stockStatus,
            stockStatusLabel,
            stockStatusCssClass,
          }
        : root
    );
  }

  private async _mapToPickerVariant(
    variant: ProductRootDetailDto["variants"][0],
    root: ProductRootDetailDto
  ): Promise<PickerVariant> {
    // Use backend-calculated available stock from the variant DTO (single source of truth)
    const availableStock = variant.totalStock;

    // Check if any warehouse tracks stock
    const trackStock = variant.warehouseStock.some((ws) => ws.trackStock);

    // Get eligibility from backend API - this is the single source of truth
    // Backend consolidates: region eligibility, stock availability, availableForPurchase flag, aggregate stock status
    let canSelect = true;
    let blockedReason: string | null = null;
    let canShipToRegion = true;
    let fulfillingWarehouseId: string | null = null;
    let fulfillingWarehouseName: string | null = null;
    let aggregateStockStatus = variant.stockStatus as PickerVariant["stockStatus"];
    let aggregateStockStatusLabel = variant.stockStatusLabel;
    let aggregateStockStatusCssClass = variant.stockStatusCssClass;

    // In property editor mode, skip warehouse/shipping eligibility checks
    // All variants are selectable for content editing purposes
    if (!this._isPropertyEditorMode) {
      if (this._config?.shippingAddress && !root.isDigitalProduct) {
        // Use centralized backend API to determine fulfillment options with region check
        const fulfillmentResult = await this._getFulfillmentOptions(variant.id);
        canSelect = fulfillmentResult.canAddToOrder;
        blockedReason = fulfillmentResult.blockedReason;
        canShipToRegion = fulfillmentResult.canAddToOrder; // If can add to order, region is valid
        fulfillingWarehouseId = fulfillmentResult.warehouseId;
        fulfillingWarehouseName = fulfillmentResult.warehouseName;
        if (fulfillmentResult.aggregateStockStatusLabel && fulfillmentResult.aggregateStockStatusCssClass) {
          aggregateStockStatus = fulfillmentResult.aggregateStockStatus;
          aggregateStockStatusLabel = fulfillmentResult.aggregateStockStatusLabel;
          aggregateStockStatusCssClass = fulfillmentResult.aggregateStockStatusCssClass;
        }
      } else if (!root.isDigitalProduct && variant.warehouseStock.length > 0) {
        // No address = use backend API to get highest-priority warehouse with stock
        const defaultWarehouse = await this._getDefaultFulfillingWarehouse(variant.id);
        canSelect = defaultWarehouse.canAddToOrder;
        blockedReason = defaultWarehouse.blockedReason;
        fulfillingWarehouseId = defaultWarehouse.warehouseId;
        fulfillingWarehouseName = defaultWarehouse.warehouseName;
        if (defaultWarehouse.aggregateStockStatusLabel && defaultWarehouse.aggregateStockStatusCssClass) {
          aggregateStockStatus = defaultWarehouse.aggregateStockStatus;
          aggregateStockStatusLabel = defaultWarehouse.aggregateStockStatusLabel;
          aggregateStockStatusCssClass = defaultWarehouse.aggregateStockStatusCssClass;
        }
      }
    }

    // Use fulfilling warehouse's stock status if available, otherwise use backend-provided aggregate status
    let stockStatus: PickerVariant["stockStatus"] = aggregateStockStatus as PickerVariant["stockStatus"];
    let stockStatusLabel = aggregateStockStatusLabel;
    let stockStatusCssClass = aggregateStockStatusCssClass;
    if (fulfillingWarehouseId) {
      const fulfilling = variant.warehouseStock.find((ws) => ws.warehouseId === fulfillingWarehouseId);
      if (fulfilling) {
        stockStatus = fulfilling.stockStatus;
        stockStatusLabel = fulfilling.stockStatusLabel;
        stockStatusCssClass = fulfilling.stockStatusCssClass;
      }
    }

    return {
      id: variant.id,
      productRootId: root.id,
      name: variant.name,
      rootName: root.rootName,
      sku: variant.sku,
      price: variant.price,
      imageUrl: getVariantImageUrl(variant, root.rootImages),
      optionValuesDisplay: buildOptionValuesDisplay(variant),
      canSelect,
      blockedReason,
      availableStock,
      stockStatus,
      stockStatusLabel,
      stockStatusCssClass,
      trackStock,
      canShipToRegion,
      regionMessage: blockedReason, // Use blockedReason for any message (region or other)
      fulfillingWarehouseId,
      fulfillingWarehouseName,
      warehouseStock: variant.warehouseStock,
      isDigitalProduct: root.isDigitalProduct,
    };
  }

  // ============================================
  // Fulfillment Options (centralized backend API)
  // ============================================

  /**
   * Get fulfillment options for a product variant using the centralized backend API.
   * This is a single API call that determines the best warehouse for fulfillment
   * based on priority, region eligibility, and stock availability.
   */
  private async _getFulfillmentOptions(
    variantId: string
  ): Promise<{
    canAddToOrder: boolean;
    warehouseId: string | null;
    warehouseName: string | null;
    blockedReason: string | null;
    aggregateStockStatus: PickerVariant["stockStatus"];
    aggregateStockStatusLabel: string | null;
    aggregateStockStatusCssClass: string | null;
  }> {
    const address = this._config?.shippingAddress;
    if (!address) {
      return {
        canAddToOrder: true,
        warehouseId: null,
        warehouseName: null,
        blockedReason: null,
        aggregateStockStatus: "InStock",
        aggregateStockStatusLabel: null,
        aggregateStockStatusCssClass: null,
      };
    }

    try {
      const { data, error } = await MerchelloApi.getProductFulfillmentOptions(
        variantId,
        address.countryCode,
        address.regionCode
      );

      if (error) {
        return {
          canAddToOrder: false,
          warehouseId: null,
          warehouseName: null,
          blockedReason: localizeTerm(this, "merchelloShared_unableToCheckFulfilment", "Unable to check fulfilment"),
          aggregateStockStatus: "OutOfStock",
          aggregateStockStatusLabel: null,
          aggregateStockStatusCssClass: null,
        };
      }

      // Use backend-provided values - this is the single source of truth
      // Backend consolidates: region eligibility, stock availability, availableForPurchase flag, aggregate stock status
      return {
        canAddToOrder: data?.canAddToOrder ?? false,
        warehouseId: data?.fulfillingWarehouse?.id ?? null,
        warehouseName: data?.fulfillingWarehouse?.name ?? null,
        blockedReason: data?.blockedReason ?? null,
        aggregateStockStatus: data?.aggregateStockStatus ?? "InStock",
        aggregateStockStatusLabel: data?.aggregateStockStatusLabel ?? null,
        aggregateStockStatusCssClass: data?.aggregateStockStatusCssClass ?? null,
      };
    } catch {
      return {
        canAddToOrder: false,
        warehouseId: null,
        warehouseName: null,
        blockedReason: localizeTerm(this, "merchelloShared_unableToCheckFulfilment", "Unable to check fulfilment"),
        aggregateStockStatus: "OutOfStock",
        aggregateStockStatusLabel: null,
        aggregateStockStatusCssClass: null,
      };
    }
  }

  /**
   * Get the default fulfilling warehouse for a product variant when no shipping address is known.
   * Uses the centralized backend API to select based on warehouse priority and stock availability.
   */
  private async _getDefaultFulfillingWarehouse(
    variantId: string
  ): Promise<{
    canAddToOrder: boolean;
    warehouseId: string | null;
    warehouseName: string | null;
    blockedReason: string | null;
    aggregateStockStatus: PickerVariant["stockStatus"];
    aggregateStockStatusLabel: string | null;
    aggregateStockStatusCssClass: string | null;
  }> {
    try {
      const { data, error } = await MerchelloApi.getDefaultFulfillingWarehouse(variantId);

      if (error) {
        return {
          canAddToOrder: false,
          warehouseId: null,
          warehouseName: null,
          blockedReason: localizeTerm(this, "merchelloShared_unableToCheckFulfilment", "Unable to check fulfilment"),
          aggregateStockStatus: "OutOfStock",
          aggregateStockStatusLabel: null,
          aggregateStockStatusCssClass: null,
        };
      }

      // Use backend-provided values - this is the single source of truth
      return {
        canAddToOrder: data?.canAddToOrder ?? false,
        warehouseId: data?.fulfillingWarehouse?.id ?? null,
        warehouseName: data?.fulfillingWarehouse?.name ?? null,
        blockedReason: data?.blockedReason ?? null,
        aggregateStockStatus: data?.aggregateStockStatus ?? "InStock",
        aggregateStockStatusLabel: data?.aggregateStockStatusLabel ?? null,
        aggregateStockStatusCssClass: data?.aggregateStockStatusCssClass ?? null,
      };
    } catch {
      return {
        canAddToOrder: false,
        warehouseId: null,
        warehouseName: null,
        blockedReason: localizeTerm(this, "merchelloShared_unableToCheckFulfilment", "Unable to check fulfilment"),
        aggregateStockStatus: "OutOfStock",
        aggregateStockStatusLabel: null,
        aggregateStockStatusCssClass: null,
      };
    }
  }

  // ============================================
  // Event Handlers
  // ============================================

  private _handleSearchInput(e: Event): void {
    const input = e.target as HTMLInputElement;
    if (this._searchDebounceTimer) {
      clearTimeout(this._searchDebounceTimer);
    }
    this._searchDebounceTimer = setTimeout(() => {
      this._searchTerm = input.value;
      this._page = 1;
      this._loadProducts();
    }, 300);
  }

  private _handleSearchClear(): void {
    if (this._searchDebounceTimer) {
      clearTimeout(this._searchDebounceTimer);
      this._searchDebounceTimer = null;
    }
    this._searchTerm = "";
    this._page = 1;
    this._loadProducts();
  }

  private _handlePageChange(page: number): void {
    this._page = page;
    this._loadProducts();
  }

  private async _handleToggleExpand(rootId: string): Promise<void> {
    const root = this._productRoots.find((r) => r.id === rootId);
    if (!root) return;

    const nextExpanded = !root.isExpanded;
    this._productRoots = this._productRoots.map((r) =>
      r.id === rootId ? { ...r, isExpanded: nextExpanded } : r
    );

    // If expanding and variants are not loaded yet, load them now (loader bar displays while fetching)
    if (nextExpanded && !root.variantsLoaded) {
      await this._loadVariantsForRoot(rootId);
    }
  }

  private _handleRootSelect(root: PickerProductRoot): void {
    // Toggle root selection
    if (this._selectedRoots.has(root.id)) {
      this._selectedRoots.delete(root.id);
    } else {
      // Check if we've reached max items
      if (this._selectedRoots.size >= this._maxItems) {
        // At max - if single-select (max=1), replace selection
        if (this._maxItems === 1) {
          this._selectedRoots.clear();
        } else {
          // Already at max, can't add more
          return;
        }
      }
      this._selectedRoots.set(root.id, root);
    }
    this._selectedRoots = new Map(this._selectedRoots);
  }

  private _handleVariantSelect(variant: PickerVariant): void {
    if (!variant.canSelect) return;

    // Property editor mode - simplified selection (no addons, no shipping)
    if (this._isPropertyEditorMode) {
      // Toggle selection if already selected
      if (this._selections.has(variant.id)) {
        this._selections.delete(variant.id);
        this._selections = new Map(this._selections);
        return;
      }

      // Check if we've reached max items
      if (this._selections.size >= this._maxItems) {
        // At max - if single-select (max=1), replace selection
        if (this._maxItems === 1) {
          this._selections.clear();
        } else {
          // Already at max, can't add more
          return;
        }
      }

      // Add simplified selection (no warehouse/shipping info)
      const selection: ProductPickerSelection = {
        productId: variant.id,
        productRootId: variant.productRootId,
        name: variant.optionValuesDisplay
          ? `${variant.rootName} - ${variant.optionValuesDisplay}`
          : variant.rootName,
        sku: variant.sku,
        price: variant.price,
        imageUrl: variant.imageUrl,
      };

      this._selections.set(variant.id, selection);
      this._selections = new Map(this._selections);
      return;
    }

    // Order editing mode: allow toggling off an already-selected variant
    if (this._selections.has(variant.id)) {
      this._selections.delete(variant.id);
      this._selections = new Map(this._selections);
      return;
    }

    // Check if product has add-on options and showAddons is enabled
    if (this._showAddons) {
      const productDetail = this._productDetailCache.get(variant.productRootId);
      if (productDetail) {
        const addonOptions = this._getAddonOptions(productDetail);
        if (addonOptions.length > 0) {
          // Show add-on selection view
          this._pendingAddonSelection = {
            variant,
            addonOptions,
            rootName: variant.rootName,
          };
          this._selectedAddons = new Map();
          this._addonPreviewError = null;
          // Initialize addon price preview with base price
          this._addonPricePreview = {
            basePrice: variant.price,
            addonsTotal: 0,
            totalPrice: variant.price,
          };
          this._isLoadingAddonPreview = false;
          this._viewState = "addon-selection";
          return;
        }
      }
    }

    // Digital products bypass warehouse/shipping selection
    if (variant.isDigitalProduct) {
      this._addDigitalVariantSelection(variant, []);
      return;
    }

    // No add-ons or showAddons disabled - go to shipping selection
    this._transitionToShippingSelection(variant, []);
  }

  private _addDigitalVariantSelection(variant: PickerVariant, addons: SelectedAddon[]): void {
    const emptyGuid = "00000000-0000-0000-0000-000000000000";
    const digitalDeliveryLabel = localizeTerm(this, "merchelloShared_digitalDelivery", "Digital delivery");
    const selection: ProductPickerSelection = {
      productId: variant.id,
      productRootId: variant.productRootId,
      name: variant.optionValuesDisplay
        ? `${variant.rootName} - ${variant.optionValuesDisplay}`
        : variant.rootName,
      sku: variant.sku,
      price: variant.price,
      imageUrl: variant.imageUrl,
      warehouseId: emptyGuid,
      warehouseName: digitalDeliveryLabel,
      selectedAddons: addons.length > 0 ? addons : undefined,
      shippingOptionId: emptyGuid,
      shippingOptionName: digitalDeliveryLabel,
      isDigitalProduct: true,
    };

    this._selections.set(variant.id, selection);
    this._selections = new Map(this._selections);
    this._viewState = "product-selection";
    this._pendingAddonSelection = null;
    this._selectedAddons = new Map();
    this._addonPricePreview = null;
    this._isLoadingAddonPreview = false;
    this._addonPreviewError = null;
  }

  private _getAddonOptions(productDetail: ProductRootDetailDto): PickerAddonOption[] {
    // Filter to non-variant options only (isVariant === false)
    return productDetail.productOptions
      .filter((opt) => !opt.isVariant && opt.values.length > 0)
      .map((opt) => ({
        id: opt.id,
        name: opt.name ?? "",
        alias: opt.alias,
        optionUiAlias: opt.optionUiAlias,
        isMultiSelect: opt.isMultiSelect,
        isRequired: opt.isRequired ?? false,
        values: opt.values.map((v) => ({
          id: v.id,
          name: v.name ?? "",
          priceAdjustment: v.priceAdjustment,
          costAdjustment: v.costAdjustment,
          skuSuffix: v.skuSuffix,
          weightKg: v.weightKg,
        })),
      }));
  }

  // ============================================
  // Add-on Selection Handlers
  // ============================================

  private _handleAddonSelect(option: PickerAddonOption, value: PickerAddonOption["values"][0]): void {
    const addon: SelectedAddon = {
      optionId: option.id,
      optionName: option.name,
      valueId: value.id,
      valueName: value.name,
      priceAdjustment: value.priceAdjustment,
      costAdjustment: value.costAdjustment,
      skuSuffix: value.skuSuffix,
      weightKg: value.weightKg,
      lengthCm: value.lengthCm,
      widthCm: value.widthCm,
      heightCm: value.heightCm,
    };

    const selectedForOption = this._selectedAddons.get(option.id) ?? [];
    const isAlreadySelected = selectedForOption.some((selected) => selected.valueId === value.id);

    if (option.isMultiSelect) {
      const nextSelectedForOption = isAlreadySelected
        ? selectedForOption.filter((selected) => selected.valueId !== value.id)
        : [...selectedForOption, addon];

      if (nextSelectedForOption.length === 0) {
        this._selectedAddons.delete(option.id);
      } else {
        this._selectedAddons.set(option.id, nextSelectedForOption);
      }
    } else {
      if (isAlreadySelected) {
        this._selectedAddons.delete(option.id);
      } else {
        this._selectedAddons.set(option.id, [addon]);
      }
    }

    this._selectedAddons = new Map(this._selectedAddons);
    this._fetchAddonPricePreviewDebounced();
  }

  private _handleAddonClear(optionId: string): void {
    this._selectedAddons.delete(optionId);
    this._selectedAddons = new Map(this._selectedAddons);
    this._fetchAddonPricePreviewDebounced();
  }

  private _getSelectedAddons(): SelectedAddon[] {
    return Array.from(this._selectedAddons.values()).flat();
  }

  private _getMissingRequiredAddonOptions(): PickerAddonOption[] {
    const pending = this._pendingAddonSelection;
    if (!pending) {
      return [];
    }

    return pending.addonOptions.filter((option) => {
      if (!option.isRequired) {
        return false;
      }

      const selectedForOption = this._selectedAddons.get(option.id) ?? [];
      return selectedForOption.length === 0;
    });
  }

  /**
   * Fetch addon price preview from backend API with debouncing.
   * This is the single source of truth for addon pricing calculations.
   */
  private _fetchAddonPricePreviewDebounced(): void {
    if (this._addonPreviewDebounceTimer) {
      clearTimeout(this._addonPreviewDebounceTimer);
    }
    this._addonPreviewDebounceTimer = setTimeout(() => {
      void this._fetchAddonPricePreview();
    }, 150);
  }

  private async _fetchAddonPricePreview(): Promise<void> {
    const pending = this._pendingAddonSelection;
    if (!pending) return;

    const requestId = ++this._addonPreviewRequestId;

    // Clear any previous error
    this._addonPreviewError = null;

    // If no addons selected, just use the base price
    const selectedAddons = this._getSelectedAddons();
    if (selectedAddons.length === 0) {
      this._addonPricePreview = {
        basePrice: pending.variant.price,
        addonsTotal: 0,
        totalPrice: pending.variant.price,
      };
      this._isLoadingAddonPreview = false;
      return;
    }

    this._isLoadingAddonPreview = true;

    const request = {
      selectedAddons: selectedAddons.map((addon) => ({
        optionId: addon.optionId,
        valueId: addon.valueId,
      })),
    };

    const { data, error } = await MerchelloApi.previewAddonPrice(pending.variant.id, request);

    // Guard against race condition - user may have navigated away or triggered newer request
    if (!this.isConnected || requestId !== this._addonPreviewRequestId || !this._pendingAddonSelection) {
      return;
    }

    if (error) {
      // Do NOT fall back to local calculation - show error state instead
      // Backend is single source of truth for pricing
      this._addonPricePreview = null;
      this._addonPreviewError = localizeTerm(
        this,
        "merchelloShared_unableToCalculatePrice",
        "Unable to calculate price. Please try again.",
      );
    } else if (data) {
      this._addonPricePreview = {
        basePrice: data.basePrice,
        addonsTotal: data.addonsTotal,
        totalPrice: data.totalPrice,
      };
    }

    this._isLoadingAddonPreview = false;
  }

  private _handleBackToProducts(): void {
    this._viewState = "product-selection";
    this._pendingAddonSelection = null;
    this._selectedAddons = new Map();
    this._addonPricePreview = null;
    this._isLoadingAddonPreview = false;
    this._addonPreviewError = null;
  }

  private _handleSkipAddons(): void {
    if (!this._pendingAddonSelection) return;
    if (this._getMissingRequiredAddonOptions().length > 0) return;

    const variant = this._pendingAddonSelection.variant;
    this._pendingAddonSelection = null;
    this._selectedAddons = new Map();
    this._addonPricePreview = null;
    this._addonPreviewError = null;
    this._isLoadingAddonPreview = false;

    if (variant.isDigitalProduct) {
      this._addDigitalVariantSelection(variant, []);
      return;
    }

    // Transition to shipping selection with no add-ons
    this._transitionToShippingSelection(variant, [], variant.price);
  }

  private _handleConfirmWithAddons(): void {
    if (!this._pendingAddonSelection) return;
    if (this._getMissingRequiredAddonOptions().length > 0) return;

    const variant = this._pendingAddonSelection.variant;
    const addons = this._getSelectedAddons();
    const previewTotalPrice = this._addonPricePreview?.totalPrice ?? variant.price;
    this._pendingAddonSelection = null;
    this._selectedAddons = new Map();
    this._addonPricePreview = null;
    this._addonPreviewError = null;
    this._isLoadingAddonPreview = false;

    if (variant.isDigitalProduct) {
      this._addDigitalVariantSelection(variant, addons);
      return;
    }

    // Transition to shipping selection with selected add-ons
    this._transitionToShippingSelection(variant, addons, previewTotalPrice);
  }

  // ============================================
  // Shipping Selection Handlers
  // ============================================

  private async _transitionToShippingSelection(
    variant: PickerVariant,
    addons: SelectedAddon[],
    resolvedTotalPrice?: number
  ): Promise<void> {
    if (variant.isDigitalProduct) {
      this._addDigitalVariantSelection(variant, addons);
      return;
    }

    const warehouseId = variant.fulfillingWarehouseId;
    const warehouseName = variant.fulfillingWarehouseName;

    if (!warehouseId || !warehouseName) {
      this._errorMessage = localizeTerm(
        this,
        "merchelloShared_unableToResolveWarehouse",
        "Unable to resolve a fulfilling warehouse for this product.",
      );
      this._viewState = "product-selection";
      return;
    }

    // Use backend-calculated total price, falling back to base price if no addons were selected
    const totalPrice = resolvedTotalPrice ?? this._addonPricePreview?.totalPrice ?? variant.price;

    // Set up pending shipping selection with loading state
    this._pendingShippingSelection = {
      variant,
      addons,
      totalPrice,
      warehouseId,
      warehouseName,
      isLoadingOptions: true,
      shippingError: null,
      shippingOptions: [],
    };
    this._selectedShippingOptionId = null;
    this._viewState = "shipping-selection";

    await this._loadShippingOptionsForPending();
  }

  private async _loadShippingOptionsForPending(): Promise<void> {
    const pending = this._pendingShippingSelection;
    if (!pending) return;

    const address = this._config?.shippingAddress;
    if (!address) {
      this._pendingShippingSelection = {
        ...pending,
        isLoadingOptions: false,
        shippingError: localizeTerm(
          this,
          "merchelloShared_noShippingDestination",
          "No shipping destination configured on this order.",
        ),
      };
      return;
    }

    this._pendingShippingSelection = {
      ...pending,
      isLoadingOptions: true,
      shippingError: null,
    };

    const shippingRequestId = ++this._shippingRequestId;
    const { data, error } = await MerchelloApi.getShippingOptionsForWarehouse(
      pending.warehouseId,
      address.countryCode,
      address.regionCode
    );

    // Guard against race condition - user may have navigated away during API call
    if (!this.isConnected || shippingRequestId !== this._shippingRequestId || !this._pendingShippingSelection) {
      return;
    }

    if (error || !data) {
      this._pendingShippingSelection = {
        ...this._pendingShippingSelection,
        isLoadingOptions: false,
        shippingError:
          error?.message ??
          localizeTerm(
            this,
            "merchelloShared_failedToLoadShippingOptions",
            "Failed to load shipping options. Please try again.",
          ),
      };
      return;
    }

    if (!data.canShipToDestination) {
      this._pendingShippingSelection = {
        ...this._pendingShippingSelection,
        isLoadingOptions: false,
        shippingError:
          data.message ??
          localizeTerm(
            this,
            "merchelloShared_warehouseCannotShipDestination",
            "This warehouse cannot ship to the selected destination.",
          ),
        shippingOptions: [],
      };
      return;
    }

    // Map API response to picker format
    const shippingOptions: ShippingOptionForPicker[] = data.availableOptions.map((opt) => ({
      id: opt.id,
      name: opt.name,
      deliveryTimeDescription: opt.deliveryTimeDescription,
      estimatedCost: opt.estimatedCost ?? null,
      isEstimate: opt.isEstimate,
      isNextDay: opt.isNextDay,
    }));

    this._pendingShippingSelection = {
      ...this._pendingShippingSelection,
      isLoadingOptions: false,
      shippingError: null,
      shippingOptions,
    };

    // Auto-select first option if only one available
    if (shippingOptions.length === 1) {
      this._selectedShippingOptionId = shippingOptions[0].id;
    }
  }

  private _handleShippingOptionSelect(optionId: string): void {
    this._selectedShippingOptionId = optionId;
  }

  private _handleBackFromShipping(): void {
    const pending = this._pendingShippingSelection;
    this._pendingShippingSelection = null;
    this._selectedShippingOptionId = null;

    // Return to add-on selection with preserved choices if this product has add-ons
    if (pending && this._showAddons) {
      const productDetail = this._productDetailCache.get(pending.variant.productRootId);
      const addonOptions = productDetail ? this._getAddonOptions(productDetail) : [];
      if (addonOptions.length > 0) {
        const restoredAddons = new Map<string, SelectedAddon[]>();
        for (const addon of pending.addons) {
          const existing = restoredAddons.get(addon.optionId) ?? [];
          restoredAddons.set(addon.optionId, [...existing, addon]);
        }
        this._pendingAddonSelection = {
          variant: pending.variant,
          addonOptions,
          rootName: pending.variant.rootName,
        };
        this._selectedAddons = restoredAddons;
        this._addonPreviewError = null;
        this._viewState = "addon-selection";
        void this._fetchAddonPricePreview();
        return;
      }
    }

    this._viewState = "product-selection";
    this._addonPricePreview = null;
    this._addonPreviewError = null;
  }

  private _handleConfirmWithShipping(): void {
    if (!this._pendingShippingSelection || !this._selectedShippingOptionId) return;

    const selectedOption = this._pendingShippingSelection.shippingOptions.find(
      (opt) => opt.id === this._selectedShippingOptionId
    );
    if (!selectedOption) return;

    const { variant, addons, warehouseId, warehouseName } = this._pendingShippingSelection;

    // Add selection with shipping info
    const selection: ProductPickerSelection = {
      productId: variant.id,
      productRootId: variant.productRootId,
      name: variant.optionValuesDisplay
        ? `${variant.rootName} - ${variant.optionValuesDisplay}`
        : variant.rootName,
      sku: variant.sku,
      price: variant.price,
      imageUrl: variant.imageUrl,
      warehouseId,
      warehouseName,
      selectedAddons: addons.length > 0 ? addons : undefined,
      shippingOptionId: selectedOption.id,
      shippingOptionName: selectedOption.name,
    };

    this._selections.set(variant.id, selection);
    this._selections = new Map(this._selections);

    // Reset and return to product list
    this._viewState = "product-selection";
    this._pendingShippingSelection = null;
    this._selectedShippingOptionId = null;
    this._addonPricePreview = null;
    this._addonPreviewError = null;
  }

  private _handleAdd(): void {
    // In selectRoots mode, convert root selections to ProductPickerSelection format
    if (this._selectRoots) {
      const selections: ProductPickerSelection[] = Array.from(this._selectedRoots.values()).map((root) => ({
        productId: root.id, // Use root ID as productId for compatibility
        productRootId: root.id,
        name: root.rootName,
        sku: null, // Roots don't have SKUs
        price: root.minPrice ?? 0,
        imageUrl: root.imageUrl,
      }));
      this.value = { selections };
      this.modalContext?.submit();
      return;
    }

    // Normal mode: return variant selections
    this.value = {
      selections: Array.from(this._selections.values()),
    };
    this.modalContext?.submit();
  }

  private _handleCancel(): void {
    this.modalContext?.reject();
  }

  // ============================================
  // Render Methods
  // ============================================

  private _renderSearch() {
    return html`
      <div class="search-container">
        <uui-input
          ${umbFocus()}
          type="text"
          placeholder=${localizeTerm(this, "merchelloShared_searchByNameOrSku", "Search by name or SKU...")}
          .value=${this._searchTerm}
          @input=${this._handleSearchInput}
          label=${localizeTerm(this, "merchelloShared_searchProducts", "Search products")}
        >
          <uui-icon name="icon-search" slot="prepend"></uui-icon>
          ${this._searchTerm
            ? html`
                <uui-button
                  slot="append"
                  compact
                  look="secondary"
                  label=${localizeTerm(this, "merchelloCommon_clear", "Clear")}
                  @click=${this._handleSearchClear}
                >
                  <uui-icon name="icon-wrong"></uui-icon>
                </uui-button>
              `
            : nothing}
        </uui-input>
      </div>
    `;
  }

  private _renderContent() {
    if (this._isLoading) {
      return html`<div class="loading"><uui-loader></uui-loader></div>`;
    }

    if (this._errorMessage) {
      return html`<div class="error">${this._errorMessage}</div>`;
    }

    if (this._productRoots.length === 0) {
      return html`
        <div class="empty">
          <uui-icon name="icon-box"></uui-icon>
          <p>${localizeTerm(this, "merchelloCommon_noProductsFound", "No products found")}</p>
        </div>
      `;
    }

    return html`
      <merchello-product-picker-list
        .productRoots=${this._productRoots}
        .selectedIds=${Array.from(this._selections.keys())}
        .selectedRootIds=${Array.from(this._selectedRoots.keys())}
        .currencySymbol=${this._currencySymbol}
        .currencyCode=${this._currencyCode}
        .showImages=${this._showImages}
        .selectRoots=${this._selectRoots}
        @toggle-expand=${(e: CustomEvent<{ rootId: string }>) => this._handleToggleExpand(e.detail.rootId)}
        @variant-select=${(e: CustomEvent<{ variant: PickerVariant }>) => this._handleVariantSelect(e.detail.variant)}
        @root-select=${(e: CustomEvent<{ root: PickerProductRoot }>) => this._handleRootSelect(e.detail.root)}
      ></merchello-product-picker-list>
      ${this._renderPagination()}
    `;
  }

  private _renderPagination() {
    if (this._totalPages <= 1) return nothing;

    return html`
      <div class="pagination">
        <uui-button
          look="secondary"
          label=${localizeTerm(this, "merchelloShared_previousPage", "Previous page")}
          ?disabled=${this._page <= 1}
          @click=${() => this._handlePageChange(this._page - 1)}
        >
          ${localizeTerm(this, "merchelloCommon_previous", "Previous")}
        </uui-button>
        <span class="page-info">
          ${localizeTerm(this, "merchelloCommon_pageOf", "Page %0% of %1%", this._page, this._totalPages)}
        </span>
        <uui-button
          look="secondary"
          label=${localizeTerm(this, "merchelloShared_nextPage", "Next page")}
          ?disabled=${this._page >= this._totalPages}
          @click=${() => this._handlePageChange(this._page + 1)}
        >
          ${localizeTerm(this, "merchelloCommon_next", "Next")}
        </uui-button>
      </div>
    `;
  }

  private _renderSelectionSummary() {
    const count = this._selectRoots ? this._selectedRoots.size : this._selections.size;
    if (count === 0) {
      return html`<span class="selection-count">${localizeTerm(this, "merchelloShared_noProductsSelected", "No products selected")}</span>`;
    }
    const summaryText =
      count === 1
        ? localizeTerm(this, "merchelloShared_productSelectedSingular", "%0% product selected", count)
        : localizeTerm(this, "merchelloShared_productSelectedPlural", "%0% products selected", count);
    return html`<span class="selection-count">${summaryText}</span>`;
  }

  // ============================================
  // Add-on Selection View
  // ============================================

  private _renderAddonSelectionView() {
    const pending = this._pendingAddonSelection;
    if (!pending) return nothing;

    const variant = pending.variant;
    const variantName = variant.optionValuesDisplay
      ? `${variant.rootName} - ${variant.optionValuesDisplay}`
      : variant.rootName;

    // Use backend-calculated addon pricing (single source of truth)
    const preview = this._addonPricePreview;
    const hasPreviewError = this._addonPreviewError !== null;
    const basePrice = preview?.basePrice ?? variant.price;
    const addonsTotal = preview?.addonsTotal ?? 0;
    const totalPrice = preview?.totalPrice ?? variant.price;
    const missingRequiredOptions = this._getMissingRequiredAddonOptions();
    const hasMissingRequired = missingRequiredOptions.length > 0;
    const hasRequiredOptions = pending.addonOptions.some((option) => option.isRequired);

    // Disable continue if preview failed (backend is source of truth for pricing)
    const canContinue = !hasPreviewError && !this._isLoadingAddonPreview && !hasMissingRequired;
    const addonHeadline = hasRequiredOptions
      ? localizeTerm(this, "merchelloShared_selectAddons", "Select Add-ons")
      : localizeTerm(this, "merchelloShared_selectAddonsOptional", "Select Add-ons (Optional)");
    const retryLabel = localizeTerm(this, "merchelloCommon_retry", "Retry");
    const backLabel = localizeTerm(this, "merchelloCommon_back", "Back");
    const skipAddonsLabel = localizeTerm(this, "merchelloShared_skipAddons", "Skip Add-ons");
    const continueLabel = localizeTerm(this, "merchelloCommon_continue", "Continue");
    const missingNames = missingRequiredOptions.map((option) => option.name).join(", ");
    const missingRequiredMessage =
      missingRequiredOptions.length === 1
        ? localizeTerm(this, "merchelloShared_selectRequiredAddonSingular", "Select required add-on: %0%", missingNames)
        : localizeTerm(this, "merchelloShared_selectRequiredAddonPlural", "Select required add-ons: %0%", missingNames);

    return html`
      <umb-body-layout headline=${addonHeadline}>
        <div id="main">
          ${hasPreviewError
            ? html`
                <div class="addon-error">
                  <uui-icon name="icon-alert"></uui-icon>
                  <span>${this._addonPreviewError}</span>
                  <uui-button
                    look="secondary"
                    compact
                    label=${retryLabel}
                    @click=${() => this._fetchAddonPricePreview()}
                  >
                    ${retryLabel}
                  </uui-button>
                </div>
              `
            : nothing}

          ${hasMissingRequired
            ? html`
                <div class="addon-error">
                  <uui-icon name="icon-alert"></uui-icon>
                  <span>${missingRequiredMessage}</span>
                </div>
              `
            : nothing}

          <div class="addon-product-summary">
            <div class="product-info">
              <strong>${variantName}</strong>
              ${variant.sku ? html`<span class="sku">${variant.sku}</span>` : nothing}
            </div>
            <div class="product-pricing ${this._isLoadingAddonPreview ? "loading" : ""} ${hasPreviewError ? "error" : ""}">
              <span class="base-price">${formatPrice(basePrice, this._currencySymbol, this._currencyCode)}</span>
              ${!hasPreviewError && addonsTotal !== 0
                ? html`
                    <span class="addon-total">
                      ${addonsTotal > 0 ? "+" : ""}${formatPrice(addonsTotal, this._currencySymbol, this._currencyCode)}
                    </span>
                    <span class="total-price">= ${formatPrice(totalPrice, this._currencySymbol, this._currencyCode)}</span>
                  `
                : nothing}
              ${this._isLoadingAddonPreview ? html`<uui-loader-circle></uui-loader-circle>` : nothing}
            </div>
          </div>

          <div class="addon-options">
            ${pending.addonOptions.map((option) => this._renderAddonOption(option))}
          </div>
        </div>

        <div slot="actions">
          <uui-button look="secondary" label=${backLabel} @click=${this._handleBackToProducts}>
            <uui-icon name="icon-arrow-left"></uui-icon>
            ${backLabel}
          </uui-button>
          ${hasRequiredOptions
            ? nothing
            : html`
                <uui-button look="secondary" label=${skipAddonsLabel} @click=${this._handleSkipAddons}>
                  ${skipAddonsLabel}
                </uui-button>
              `}
          <uui-button
            look="primary"
            color="positive"
            label=${continueLabel}
            ?disabled=${!canContinue}
            @click=${this._handleConfirmWithAddons}
          >
            ${continueLabel}
          </uui-button>
        </div>
      </umb-body-layout>
    `;
  }

  private _renderAddonOption(option: PickerAddonOption) {
    const selectedAddons = this._selectedAddons.get(option.id) ?? [];
    const hasSelection = selectedAddons.length > 0;
    const selectionMode = option.isMultiSelect
      ? localizeTerm(this, "merchelloShared_multiSelect", "multi-select")
      : localizeTerm(this, "merchelloShared_singleSelect", "single-select");
    const requirement = option.isRequired
      ? localizeTerm(this, "merchelloShared_requiredLower", "required")
      : localizeTerm(this, "merchelloShared_optionalLower", "optional");
    const clearLabel = localizeTerm(this, "merchelloCommon_clear", "Clear");

    return html`
      <div class="addon-option">
        <div class="addon-option-header">
          <span class="addon-option-name">${option.name}</span>
          <span class="addon-optional">(${requirement}, ${selectionMode})</span>
          ${hasSelection
            ? html`
                <uui-button compact look="secondary" label=${clearLabel} @click=${() => this._handleAddonClear(option.id)}>
                  ${clearLabel}
                </uui-button>
              `
            : nothing}
        </div>
        <div class="addon-values">
          ${option.values.map((value) =>
            this._renderAddonValue(option, value, selectedAddons.some((selected) => selected.valueId === value.id))
          )}
        </div>
      </div>
    `;
  }

  private _renderAddonValue(option: PickerAddonOption, value: PickerAddonOption["values"][0], isSelected: boolean) {
    return html`
      <button
        type="button"
        class="addon-value-button ${isSelected ? "selected" : ""}"
        @click=${() => this._handleAddonSelect(option, value)}
      >
        <span class="value-name">${value.name}</span>
        ${value.priceAdjustment !== 0
          ? html`
              <span class="value-price ${value.priceAdjustment > 0 ? "positive" : "negative"}">
                ${value.priceAdjustment > 0 ? "+" : ""}${formatPrice(value.priceAdjustment, this._currencySymbol, this._currencyCode)}
              </span>
            `
          : nothing}
      </button>
    `;
  }

  // ============================================
  // Shipping Selection View
  // ============================================

  private _renderShippingSelectionView() {
    const pending = this._pendingShippingSelection;
    if (!pending) return nothing;

    const variant = pending.variant;
    const variantName = variant.optionValuesDisplay
      ? `${variant.rootName} - ${variant.optionValuesDisplay}`
      : variant.rootName;

    // Use backend-calculated total price (stored when transitioning from addon selection)
    const totalPrice = pending.totalPrice;
    const retryLabel = localizeTerm(this, "merchelloCommon_retry", "Retry");
    const backLabel = localizeTerm(this, "merchelloCommon_back", "Back");
    const addToOrderLabel = localizeTerm(this, "merchelloShared_addToOrder", "Add to Order");

    return html`
      <umb-body-layout headline=${localizeTerm(this, "merchelloShared_selectShipping", "Select Shipping")}>
        <div id="main">
          <div class="shipping-product-summary">
            <div class="product-info">
              <strong>${variantName}</strong>
              ${variant.sku ? html`<span class="sku">${variant.sku}</span>` : nothing}
              <div class="warehouse-info">
                <uui-icon name="icon-home"></uui-icon>
                ${pending.warehouseName}
              </div>
            </div>
            <div class="product-pricing">
              <span class="total-price">${formatPrice(totalPrice, this._currencySymbol, this._currencyCode)}</span>
            </div>
          </div>

          ${pending.isLoadingOptions
            ? html`<div class="loading"><uui-loader></uui-loader></div>`
            : pending.shippingError
              ? html`
                  <div class="addon-error" role="alert">
                    <uui-icon name="icon-alert"></uui-icon>
                    <span>${pending.shippingError}</span>
                    <uui-button
                      look="secondary"
                      compact
                      label=${retryLabel}
                      @click=${() => this._loadShippingOptionsForPending()}
                    >
                      ${retryLabel}
                    </uui-button>
                  </div>
                `
              : pending.shippingOptions.length === 0
                ? html`<div class="no-options">${localizeTerm(this, "merchelloShared_noShippingOptionsForDestination", "No shipping options available for this destination.")}</div>`
                : html`
                    <div class="shipping-options">
                      ${pending.shippingOptions.map((option) => this._renderShippingOption(option))}
                    </div>
                  `}
        </div>

        <div slot="actions">
          <uui-button look="secondary" label=${backLabel} @click=${this._handleBackFromShipping}>
            <uui-icon name="icon-arrow-left"></uui-icon>
            ${backLabel}
          </uui-button>
          <uui-button
            look="primary"
            color="positive"
            label=${addToOrderLabel}
            ?disabled=${!this._selectedShippingOptionId || pending.isLoadingOptions}
            @click=${this._handleConfirmWithShipping}
          >
            ${addToOrderLabel}
          </uui-button>
        </div>
      </umb-body-layout>
    `;
  }

  private _renderShippingOption(option: ShippingOptionForPicker) {
    const isSelected = this._selectedShippingOptionId === option.id;

    return html`
      <button
        type="button"
        class="shipping-option-button ${isSelected ? "selected" : ""}"
        @click=${() => this._handleShippingOptionSelect(option.id)}
      >
        <div class="shipping-option-info">
          <span class="shipping-option-name">${option.name}</span>
          <span class="shipping-option-delivery">${option.deliveryTimeDescription}</span>
        </div>
        <div class="shipping-option-cost">
          ${option.estimatedCost !== null
            ? html`
                <span class="cost">${formatPrice(option.estimatedCost, this._currencySymbol, this._currencyCode)}</span>
                ${option.isEstimate ? html`<span class="estimate-label">${localizeTerm(this, "merchelloShared_estimatedAbbrev", "est.")}</span>` : nothing}
              `
            : html`<span class="cost-at-checkout">${localizeTerm(this, "merchelloShared_calculatedAtCheckout", "Calculated at checkout")}</span>`}
        </div>
      </button>
    `;
  }

  // ============================================
  // Main Render
  // ============================================

  override render() {
    // Switch between views
    if (this._viewState === "addon-selection") {
      return this._renderAddonSelectionView();
    }
    if (this._viewState === "shipping-selection") {
      return this._renderShippingSelectionView();
    }

    const selectedCount = this._selectRoots ? this._selectedRoots.size : this._selections.size;
    const cancelLabel = localizeTerm(this, "merchelloCommon_cancel", "Cancel");

    return html`
      <umb-body-layout headline=${localizeTerm(this, "merchelloCommon_selectProducts", "Select products")}>
        <div id="main">
          ${this._renderSearch()}
          ${this._config?.pricingNote
            ? html`<div class="pricing-note"><uui-icon name="icon-info"></uui-icon><span>${this._config.pricingNote}</span></div>`
            : nothing}
          <div class="product-list-container">
            ${this._renderContent()}
          </div>
        </div>

        <div slot="actions">
          ${this._renderSelectionSummary()}
          <uui-button label=${cancelLabel} look="secondary" @click=${this._handleCancel}>
            ${cancelLabel}
          </uui-button>
          <uui-button
            label=${localizeTerm(this, "merchelloShared_addSelected", "Add Selected")}
            look="primary"
            color="positive"
            ?disabled=${selectedCount === 0}
            @click=${this._handleAdd}
          >
            ${localizeTerm(this, "merchelloShared_addSelectedCount", "Add Selected (%0%)", selectedCount)}
          </uui-button>
        </div>
      </umb-body-layout>
    `;
  }

  static override styles = [
    modalLayoutStyles,
    css`
    :host {
      display: block;
    }

    #main {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-4);
      height: 100%;
    }

    .search-container {
      flex-shrink: 0;
    }

    .search-container uui-input {
      width: 100%;
    }

    .search-container uui-icon[slot="prepend"] {
      margin-inline-start: 2px;
      color: var(--uui-color-text-alt);
    }

    .pricing-note {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
      padding: var(--uui-size-space-2) var(--uui-size-space-3);
      background: var(--uui-color-surface-alt);
      border: 1px solid var(--uui-color-border);
      border-radius: var(--uui-border-radius);
      font-size: 0.8125rem;
      color: var(--uui-color-text-alt);
    }

    .product-list-container {
      flex: 1;
      overflow: auto;
      min-height: 200px;
    }

    .loading {
      display: flex;
      justify-content: center;
      align-items: center;
      padding: var(--uui-size-space-6);
    }

    .error {
      padding: var(--uui-size-space-4);
      background: var(--uui-color-danger-standalone);
      color: var(--uui-color-danger-contrast);
      border-radius: var(--uui-border-radius);
    }

    .empty {
      display: flex;
      flex-direction: column;
      align-items: center;
      justify-content: center;
      padding: var(--uui-size-space-6);
      color: var(--uui-color-text-alt);
    }

    .empty uui-icon {
      font-size: 3rem;
      margin-bottom: var(--uui-size-space-3);
    }

    .pagination {
      display: flex;
      justify-content: center;
      align-items: center;
      gap: var(--uui-size-space-3);
      padding: var(--uui-size-space-3);
      border-top: 1px solid var(--uui-color-border);
    }

    .page-info {
      font-size: 0.875rem;
      color: var(--uui-color-text-alt);
    }

    [slot="actions"] {
      display: flex;
      gap: var(--uui-size-space-3);
      align-items: center;
    }

    .selection-count {
      flex: 1;
      font-size: 0.875rem;
      color: var(--uui-color-text-alt);
    }

    /* Add-on Selection View Styles */
    .addon-product-summary {
      display: flex;
      justify-content: space-between;
      align-items: center;
      padding: var(--uui-size-space-4);
      background: var(--uui-color-surface-alt);
      border-radius: var(--uui-border-radius);
      margin-bottom: var(--uui-size-space-4);
    }

    .addon-product-summary .product-info {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-1);
    }

    .addon-product-summary .sku {
      font-size: 0.75rem;
      color: var(--uui-color-text-alt);
    }

    .addon-product-summary .product-pricing {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
      font-size: 0.875rem;
    }

    .addon-product-summary .base-price {
      font-weight: 600;
    }

    .addon-product-summary .addon-total {
      color: var(--uui-color-positive);
    }

    .addon-product-summary .total-price {
      font-weight: 700;
      color: var(--uui-color-interactive);
    }

    .addon-product-summary .product-pricing.loading {
      opacity: 0.6;
    }

    .addon-product-summary .product-pricing.error {
      opacity: 0.5;
    }

    .addon-error {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
      padding: var(--uui-size-space-3);
      background: var(--uui-color-danger-standalone);
      color: var(--uui-color-danger-contrast);
      border-radius: var(--uui-border-radius);
      margin-bottom: var(--uui-size-space-4);
    }

    .addon-error uui-icon {
      flex-shrink: 0;
    }

    .addon-error span {
      flex: 1;
    }

    .addon-product-summary .product-pricing uui-loader-circle {
      font-size: 0.75rem;
    }

    .addon-options {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-5);
    }

    .addon-option {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-2);
    }

    .addon-option-header {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
    }

    .addon-option-name {
      font-weight: 600;
    }

    .addon-optional {
      font-size: 0.75rem;
      color: var(--uui-color-text-alt);
    }

    .addon-values {
      display: flex;
      flex-wrap: wrap;
      gap: var(--uui-size-space-2);
    }

    .addon-value-button {
      display: flex;
      flex-direction: column;
      align-items: center;
      gap: var(--uui-size-space-1);
      padding: var(--uui-size-space-3) var(--uui-size-space-4);
      background: var(--uui-color-surface);
      border: 2px solid var(--uui-color-border);
      border-radius: var(--uui-border-radius);
      cursor: pointer;
      transition: all 0.15s ease;
      min-width: 100px;
    }

    .addon-value-button:hover {
      border-color: var(--uui-color-selected);
      background: var(--uui-color-surface-emphasis);
    }

    .addon-value-button.selected {
      border-color: var(--uui-color-positive);
      background: var(--uui-color-positive-surface);
    }

    .addon-value-button .value-name {
      font-weight: 500;
    }

    .addon-value-button .value-price {
      font-size: 0.75rem;
      font-weight: 600;
    }

    .addon-value-button .value-price.positive {
      color: var(--uui-color-positive);
    }

    .addon-value-button .value-price.negative {
      color: var(--uui-color-danger);
    }

    /* Shipping Selection View Styles */
    .shipping-product-summary {
      display: flex;
      justify-content: space-between;
      align-items: center;
      padding: var(--uui-size-space-4);
      background: var(--uui-color-surface-alt);
      border-radius: var(--uui-border-radius);
      margin-bottom: var(--uui-size-space-4);
    }

    .shipping-product-summary .product-info {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-1);
    }

    .shipping-product-summary .sku {
      font-size: 0.75rem;
      color: var(--uui-color-text-alt);
    }

    .shipping-product-summary .warehouse-info {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-1);
      font-size: 0.75rem;
      color: var(--uui-color-text-alt);
      margin-top: var(--uui-size-space-1);
    }

    .shipping-product-summary .warehouse-info uui-icon {
      font-size: 0.875rem;
    }

    .shipping-product-summary .product-pricing .total-price {
      font-weight: 700;
      font-size: 1rem;
    }

    .shipping-options {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-3);
    }

    .shipping-option-button {
      display: flex;
      justify-content: space-between;
      align-items: center;
      padding: var(--uui-size-space-4);
      background: var(--uui-color-surface);
      border: 2px solid var(--uui-color-border);
      border-radius: var(--uui-border-radius);
      cursor: pointer;
      transition: all 0.15s ease;
      width: 100%;
      text-align: start;
    }

    .shipping-option-button:hover {
      border-color: var(--uui-color-selected);
      background: var(--uui-color-surface-emphasis);
    }

    .shipping-option-button.selected {
      border-color: var(--uui-color-positive);
      background: var(--uui-color-positive-surface);
    }

    .shipping-option-info {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-1);
    }

    .shipping-option-name {
      font-weight: 600;
    }

    .shipping-option-delivery {
      font-size: 0.75rem;
      color: var(--uui-color-text-alt);
    }

    .shipping-option-cost {
      display: flex;
      align-items: baseline;
      gap: var(--uui-size-space-1);
    }

    .shipping-option-cost .cost {
      font-weight: 700;
      font-size: 1rem;
    }

    .shipping-option-cost .estimate-label {
      font-size: 0.75rem;
      color: var(--uui-color-text-alt);
    }

    .shipping-option-cost .cost-at-checkout {
      font-size: 0.875rem;
      color: var(--uui-color-text-alt);
      font-style: italic;
    }

    .no-options {
      padding: var(--uui-size-space-4);
      text-align: center;
      color: var(--uui-color-text-alt);
      background: var(--uui-color-surface-alt);
      border-radius: var(--uui-border-radius);
    }
  `,
  ];
}

export default MerchelloProductPickerModalElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-product-picker-modal": MerchelloProductPickerModalElement;
  }
}

