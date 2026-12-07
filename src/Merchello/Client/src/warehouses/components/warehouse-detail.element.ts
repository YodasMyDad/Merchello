import { LitElement, html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { UMB_WORKSPACE_CONTEXT } from "@umbraco-cms/backoffice/workspace";
import type { UmbRoute, UmbRouterSlotChangeEvent, UmbRouterSlotInitEvent } from "@umbraco-cms/backoffice/router";
import { UMB_MODAL_MANAGER_CONTEXT, UMB_CONFIRM_MODAL } from "@umbraco-cms/backoffice/modal";
import type { UmbModalManagerContext } from "@umbraco-cms/backoffice/modal";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import type {
  WarehouseDetailDto,
  WarehouseListDto,
  SupplierDto,
  CountryInfo,
  ServiceRegionDto,
  WarehouseInventoryItemDto,
  InventoryMovementDto,
} from "@warehouses/types/warehouses.types.js";
import type { MerchelloWarehousesWorkspaceContext } from "@warehouses/contexts/warehouses-workspace.context.js";
import { MerchelloApi } from "@api/merchello-api.js";
import "@shared/components/actions-dropdown.element.js";
import { MERCHELLO_SERVICE_REGION_MODAL } from "@warehouses/modals/service-region-modal.token.js";
import { MERCHELLO_SUPPLIER_MODAL } from "@suppliers/modals/supplier-modal.token.js";
import { MERCHELLO_SHIPPING_OPTION_DETAIL_MODAL } from "@shipping/modals/shipping-option-detail-modal.token.js";
import { MERCHELLO_PRODUCT_PICKER_MODAL } from "@shared/product-picker/product-picker-modal.token.js";
import type { ShippingOptionDto } from "@shipping/types/shipping.types.js";
import type { FulfilmentProviderOptionDto } from "@fulfilment-providers/types/fulfilment-providers.types.js";
import type { ProductListItemDto, ProductSelectionChangeEventDetail } from "@products/types/product.types.js";
import {
  navigateToWarehousesList,
  getWarehousesListHref,
  replaceToWarehouseDetail,
} from "@shared/utils/navigation.js";
import { badgeStyles } from "@shared/styles/badge.styles.js";
import { formatCurrency, formatDateTime } from "@shared/utils/formatting.js";
import { getCurrencySymbol } from "@api/store-settings.js";
import type { AddressDto, SelectOption } from "@shared/types/index.js";
import type { PaginationState, PageChangeEventDetail } from "@shared/types/pagination.types.js";
import "@products/components/product-table.element.js";
import "@shared/components/pagination.element.js";
import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import { MerchelloPermissionsController } from "@permissions/controllers/permissions.controller.js";
import { MerchelloSaveShortcutController } from "@shared/controllers/save-shortcut.controller.js";

type TabId = "general" | "regions" | "options" | "products" | "inventory";

function createEmptyAddress(): AddressDto {
  return {
    name: null,
    email: null,
    phone: null,
    company: null,
    addressOne: null,
    addressTwo: null,
    townCity: null,
    countyState: null,
    postalCode: null,
    country: null,
    countryCode: null,
  };
}

@customElement("merchello-warehouse-detail")
export class MerchelloWarehouseDetailElement extends UmbElementMixin(LitElement) {
  @state() private _warehouse: WarehouseDetailDto | null = null;
  @state() private _isLoading = true;
  @state() private _isSaving = false;
  @state() private _hasAttemptedSave = false;
  #permissions = new MerchelloPermissionsController(this);
  @state() private _errorMessage: string | null = null;

  // Tab routing state
  @state() private _routes: UmbRoute[] = [];
  @state() private _routerPath?: string;
  @state() private _activePath = "";

  // Form state
  @state() private _formData: Partial<WarehouseDetailDto> = {};
  @state() private _suppliers: SupplierDto[] = [];
  @state() private _countries: CountryInfo[] = [];
  @state() private _shippingOptions: ShippingOptionDto[] = [];
  @state() private _fulfilmentProviderOptions: FulfilmentProviderOptionDto[] = [];
  @state() private _isDeletingRegion: string | null = null;
  @state() private _isDeletingOption: string | null = null;

  // Products tab state
  @state() private _warehouseProducts: ProductListItemDto[] = [];
  @state() private _productsPage = 1;
  private readonly _productsPageSize = 20;
  @state() private _productsTotalPages = 0;
  @state() private _productsTotalItems = 0;
  @state() private _productsSearch = "";
  @state() private _selectedProductIds: string[] = [];
  @state() private _isLoadingProducts = false;
  @state() private _isRemovingProducts = false;
  @state() private _productsLoaded = false;

  // Inventory & Stock Ledger tab state
  @state() private _inventoryItems: WarehouseInventoryItemDto[] = [];
  @state() private _inventoryPage = 1;
  private readonly _inventoryPageSize = 25;
  @state() private _inventoryTotalPages = 0;
  @state() private _inventoryTotalItems = 0;
  @state() private _inventorySearch = "";
  @state() private _inventoryLowStockOnly = false;
  @state() private _isLoadingInventory = false;
  @state() private _inventoryLoaded = false;
  @state() private _allWarehouses: WarehouseListDto[] = [];

  @state() private _movements: InventoryMovementDto[] = [];
  @state() private _movementsPage = 1;
  private readonly _movementsPageSize = 20;
  @state() private _movementsTotalPages = 0;
  @state() private _movementsTotalItems = 0;
  @state() private _isLoadingMovements = false;

  @state() private _activeStockAction: { mode: "adjust" | "transfer"; item: WarehouseInventoryItemDto } | null = null;
  @state() private _stockDeltaInput = "";
  @state() private _stockReasonInput = "";
  @state() private _transferDestinationId = "";
  @state() private _transferQuantityInput = "1";
  @state() private _isSubmittingStockAction = false;

  #searchDebounceTimer: ReturnType<typeof setTimeout> | null = null;
  #workspaceContext?: MerchelloWarehousesWorkspaceContext;
  #modalManager?: UmbModalManagerContext;
  #notificationContext?: UmbNotificationContext;
  #isConnected = false;

  constructor() {
    super();
    new MerchelloSaveShortcutController(this, {
      onSave: () => this._handleSave(),
      canSave: () =>
        !this._isLoading &&
        !this._isSaving &&
        this.#permissions.has(MERCHELLO_PERMISSIONS.settingsWrite),
    });
    this.consumeContext(UMB_WORKSPACE_CONTEXT, (context) => {
      this.#workspaceContext = context as MerchelloWarehousesWorkspaceContext;
      if (this.#workspaceContext) {
        this.observe(this.#workspaceContext.warehouse, (warehouse) => {
          const previousId = this._warehouse?.id;
          this._warehouse = warehouse ?? null;
          if (warehouse) {
            this._formData = { ...warehouse };
            if (warehouse.id !== previousId) {
              this._hasAttemptedSave = false;
            }
          }
          this._isLoading = !warehouse;
        }, '_warehouse');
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
    this._createRoutes();
    this._loadSuppliers();
    this._loadCountries();
    this._loadFulfilmentProviders();
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    this.#isConnected = false;
    // Clean up debounce timer to prevent memory leaks
    if (this.#searchDebounceTimer) {
      clearTimeout(this.#searchDebounceTimer);
      this.#searchDebounceTimer = null;
    }
  }

  // Tab routing
  private _createRoutes(): void {
    const stubComponent = (): HTMLElement => document.createElement("div");
    this._routes = [
      { path: "tab/general", component: stubComponent },
      { path: "tab/regions", component: stubComponent },
      { path: "tab/options", component: stubComponent },
      { path: "tab/products", component: stubComponent },
      { path: "tab/inventory", component: stubComponent },
      { path: "", redirectTo: "tab/general" },
      { path: "**", redirectTo: "tab/general" },
    ];
  }

  private _getActiveTab(): TabId {
    if (this._activePath.includes("tab/regions")) return "regions";
    if (this._activePath.includes("tab/options")) return "options";
    if (this._activePath.includes("tab/products")) return "products";
    if (this._activePath.includes("tab/inventory")) return "inventory";
    return "general";
  }

  private _onRouterInit(event: UmbRouterSlotInitEvent): void {
    this._routerPath = event.target.absoluteRouterPath;
  }

  private _onRouterChange(event: UmbRouterSlotChangeEvent): void {
    this._activePath = event.target.localActiveViewPath || "";
    // Load shipping options when navigating to options tab
    if (this._getActiveTab() === "options" && this._shippingOptions.length === 0) {
      this._loadShippingOptions();
    }
    // Load products when navigating to products tab
    if (this._getActiveTab() === "products" && !this._productsLoaded) {
      this._loadWarehouseProducts();
    }
    // Load inventory & movements when navigating to inventory tab
    if (this._getActiveTab() === "inventory" && !this._inventoryLoaded) {
      void this._loadInventoryTabData();
    }
  }

  private async _loadSuppliers(): Promise<void> {
    const { data } = await MerchelloApi.getSuppliers();
    if (!this.#isConnected) return;
    if (data) {
      this._suppliers = data;
    }
  }

  private async _loadCountries(): Promise<void> {
    const { data } = await MerchelloApi.getLocalityCountries();
    if (!this.#isConnected) return;
    if (data) {
      this._countries = data;
    }
  }

  private async _loadFulfilmentProviders(): Promise<void> {
    const { data } = await MerchelloApi.getFulfilmentProviderOptions();
    if (!this.#isConnected) return;
    if (data) {
      this._fulfilmentProviderOptions = data;
    }
  }

  private async _loadShippingOptions(): Promise<void> {
    if (!this._warehouse?.id) return;
    const { data } = await MerchelloApi.getShippingOptions();
    if (!this.#isConnected) return;
    if (data) {
      // Filter to only this warehouse's options
      this._shippingOptions = data.filter((o) => o.warehouseId === this._warehouse?.id);
    }
  }

  private _handleInputChange(field: keyof WarehouseDetailDto, value: string | undefined): void {
    this._formData = { ...this._formData, [field]: value };
  }

  private _handleAddressChange(field: string, value: string): void {
    const address = this._formData.address ?? createEmptyAddress();
    this._formData = {
      ...this._formData,
      address: {
        ...address,
        [field]: value,
      },
    };
  }

  // uui-select options
  private _getSupplierOptions(): SelectOption[] {
    return [
      { name: "None", value: "", selected: !this._formData.supplierId },
      ...this._suppliers.map((s) => ({
        name: s.name + (s.code ? ` (${s.code})` : ""),
        value: s.id,
        selected: s.id === this._formData.supplierId,
      })),
      { name: "+ Create Supplier...", value: "__create__", selected: false },
    ];
  }

  private _getCountryOptions(): SelectOption[] {
    return [
      { name: "Select country...", value: "", selected: !this._formData.address?.countryCode },
      ...this._countries.map((c) => ({
        name: c.name,
        value: c.code,
        selected: c.code === this._formData.address?.countryCode,
      })),
    ];
  }

  private _getFulfilmentProviderOptions(): SelectOption[] {
    return [
      { name: "None (use supplier default)", value: "", selected: !this._formData.fulfilmentProviderConfigurationId },
      ...this._fulfilmentProviderOptions
        .filter(p => p.isEnabled)
        .map((p) => ({
          name: p.displayName,
          value: p.configurationId,
          selected: p.configurationId === this._formData.fulfilmentProviderConfigurationId,
        })),
    ];
  }

  private _handleFulfilmentProviderChange(e: Event): void {
    const select = e.target as HTMLSelectElement;
    this._formData = { ...this._formData, fulfilmentProviderConfigurationId: select.value || undefined };
  }

  private _handleSupplierChange(e: Event): void {
    const select = e.target as HTMLSelectElement;
    const value = select.value;
    if (value === "__create__") {
      this._openCreateSupplierModal();
      // Reset selection
      this.requestUpdate();
    } else {
      this._formData = { ...this._formData, supplierId: value || undefined };
    }
  }

  private _handleCountryChange(e: Event): void {
    const select = e.target as HTMLSelectElement;
    this._handleAddressChange("countryCode", select.value);
  }

  private async _openCreateSupplierModal(): Promise<void> {
    if (!this.#modalManager) return;

    const modal = this.#modalManager.open(this, MERCHELLO_SUPPLIER_MODAL, {
      data: {},
    });

    const result = await modal.onSubmit().catch(() => undefined);
    if (!this.#isConnected) return;
    if (result?.isCreated && result.supplier) {
      this._suppliers = [...this._suppliers, result.supplier];
      this._formData = { ...this._formData, supplierId: result.supplier.id };
    }
  }

  private async _handleSave(): Promise<void> {
    this._hasAttemptedSave = true;
    this._isSaving = true;
    this._errorMessage = null;

    const isNew = this.#workspaceContext?.isNew ?? true;

    try {
      if (isNew) {
        // Create new warehouse
        const { data, error } = await MerchelloApi.createWarehouse({
          name: this._formData.name || "",
          code: this._formData.code,
          supplierId: this._formData.supplierId,
          fulfilmentProviderConfigurationId: this._formData.fulfilmentProviderConfigurationId,
          address: this._formData.address,
        });

        if (!this.#isConnected) return;

        if (error) {
          this._errorMessage = error.message;
          this.#notificationContext?.peek("danger", {
            data: { headline: "Failed to create", message: error.message || "Could not create warehouse" }
          });
          return;
        }

        if (data) {
          this._hasAttemptedSave = false;
          // Update context and navigate to edit route using SPA navigation
          this.#workspaceContext?.updateWarehouse(data);
          replaceToWarehouseDetail(data.id);
          this.#notificationContext?.peek("positive", {
            data: { headline: "Warehouse created", message: "The warehouse has been created successfully" }
          });
        }
      } else {
        // Update existing warehouse
        const { data, error } = await MerchelloApi.updateWarehouse(this._warehouse!.id, {
          name: this._formData.name,
          code: this._formData.code,
          supplierId: this._formData.supplierId,
          shouldClearSupplierId: !this._formData.supplierId && !!this._warehouse?.supplierId,
          fulfilmentProviderConfigurationId: this._formData.fulfilmentProviderConfigurationId,
          shouldClearFulfilmentProviderId: !this._formData.fulfilmentProviderConfigurationId && !!this._warehouse?.fulfilmentProviderConfigurationId,
          address: this._formData.address,
        });

        if (!this.#isConnected) return;

        if (error) {
          this._errorMessage = error.message;
          this.#notificationContext?.peek("danger", {
            data: { headline: "Failed to save", message: error.message || "Could not save changes" }
          });
          return;
        }

        if (data) {
          this._hasAttemptedSave = false;
          this.#workspaceContext?.updateWarehouse(data);
          this.#notificationContext?.peek("positive", {
            data: { headline: "Changes saved", message: "The warehouse has been updated successfully" }
          });
        }
      }
    } finally {
      if (this.#isConnected) {
        this._isSaving = false;
      }
    }
  }

  private async _handleDelete(): Promise<void> {
    if (!this._warehouse?.id) return;

    const modalContext = this.#modalManager?.open(this, UMB_CONFIRM_MODAL, {
      data: {
        headline: "Delete Warehouse",
        content: `Delete warehouse "${this._warehouse.name || "Unnamed"}". This action cannot be undone.`,
        confirmLabel: "Delete",
        color: "danger",
      },
    });

    try {
      await modalContext?.onSubmit();
    } catch {
      return; // User cancelled
    }
    if (!this.#isConnected) return; // Component disconnected while modal was open

    const { error } = await MerchelloApi.deleteWarehouse(this._warehouse.id);

    if (!this.#isConnected) return;

    if (error) {
      this._errorMessage = `Failed to delete warehouse: ${error.message}`;
      this.#notificationContext?.peek("danger", {
        data: { headline: "Failed to delete", message: error.message || "Could not delete warehouse" }
      });
      return;
    }

    this.#notificationContext?.peek("positive", {
      data: { headline: "Warehouse deleted", message: "The warehouse has been deleted successfully" }
    });
    navigateToWarehousesList();
  }

  // Service Region handlers
  private async _openServiceRegionModal(region?: ServiceRegionDto): Promise<void> {
    if (!this.#modalManager || !this._warehouse?.id) return;

    const modal = this.#modalManager.open(this, MERCHELLO_SERVICE_REGION_MODAL, {
      data: {
        warehouseId: this._warehouse.id,
        region: region,
        existingRegions: this._warehouse.serviceRegions,
      },
    });

    const result = await modal.onSubmit().catch(() => undefined);
    if (!this.#isConnected) return;
    if (result?.isSaved) {
      this.#workspaceContext?.reload();
    }
  }

  private async _handleDeleteRegion(e: Event, region: ServiceRegionDto): Promise<void> {
    e.stopPropagation();
    if (!this._warehouse?.id) return;

    const regionDisplay = region.regionDisplay || `${region.regionCode || ""} ${region.countryCode}`.trim();

    const modalContext = this.#modalManager?.open(this, UMB_CONFIRM_MODAL, {
      data: {
        headline: "Remove Service Region",
        content: `Remove service region "${regionDisplay}" from this warehouse.`,
        confirmLabel: "Remove",
        color: "danger",
      },
    });

    try {
      await modalContext?.onSubmit();
    } catch {
      return; // User cancelled
    }
    if (!this.#isConnected) return; // Component disconnected while modal was open

    this._isDeletingRegion = region.id;

    const { error } = await MerchelloApi.deleteServiceRegion(this._warehouse.id, region.id);

    if (!this.#isConnected) return;

    this._isDeletingRegion = null;

    if (error) {
      this._errorMessage = `Failed to delete region: ${error.message}`;
      this.#notificationContext?.peek("danger", {
        data: { headline: "Failed to delete", message: error.message || "Could not delete region" }
      });
      return;
    }

    this.#notificationContext?.peek("positive", {
      data: { headline: "Region deleted", message: "The service region has been removed" }
    });
    this.#workspaceContext?.reload();
  }

  // Shipping Option handlers
  private async _openShippingOptionModal(option?: ShippingOptionDto): Promise<void> {
    if (!this.#modalManager || !this._warehouse?.id) return;

    const modal = this.#modalManager.open(this, MERCHELLO_SHIPPING_OPTION_DETAIL_MODAL, {
      data: {
        optionId: option?.id,
        warehouseId: this._warehouse.id,
      },
    });

    const result = await modal.onSubmit().catch(() => undefined);
    if (!this.#isConnected) return;
    if (result?.isSaved) {
      this._loadShippingOptions();
      this.#workspaceContext?.reload();
    }
  }

  private async _handleDeleteOption(e: Event, option: ShippingOptionDto): Promise<void> {
    e.stopPropagation();

    const modalContext = this.#modalManager?.open(this, UMB_CONFIRM_MODAL, {
      data: {
        headline: "Delete Shipping Option",
        content: `Delete shipping option "${option.name}". This action cannot be undone.`,
        confirmLabel: "Delete",
        color: "danger",
      },
    });

    try {
      await modalContext?.onSubmit();
    } catch {
      return; // User cancelled
    }
    if (!this.#isConnected) return; // Component disconnected while modal was open

    this._isDeletingOption = option.id;

    const { error } = await MerchelloApi.deleteShippingOption(option.id);

    if (!this.#isConnected) return;

    this._isDeletingOption = null;

    if (error) {
      this._errorMessage = `Failed to delete option: ${error.message}`;
      this.#notificationContext?.peek("danger", {
        data: { headline: "Failed to delete", message: error.message || "Could not delete shipping option" }
      });
      return;
    }

    this.#notificationContext?.peek("positive", {
      data: { headline: "Option deleted", message: "The shipping option has been removed" }
    });
    this._loadShippingOptions();
    this.#workspaceContext?.reload();
  }

  // Products tab handlers
  private async _loadWarehouseProducts(): Promise<void> {
    if (!this._warehouse?.id) return;

    this._isLoadingProducts = true;
    const { data, error } = await MerchelloApi.getWarehouseProducts(
      this._warehouse.id,
      this._productsPage,
      this._productsPageSize,
      this._productsSearch || undefined
    );

    if (!this.#isConnected) return;

    this._isLoadingProducts = false;
    this._productsLoaded = true;

    if (error) {
      this.#notificationContext?.peek("danger", {
        data: { headline: "Failed to load products", message: error.message }
      });
      return;
    }

    if (data) {
      this._warehouseProducts = data.items;
      this._productsTotalPages = data.totalPages;
      this._productsTotalItems = data.totalItems;
    }
  }

  private _handleProductsSearchInput(e: Event): void {
    const value = (e.target as HTMLInputElement).value;

    // Clear existing debounce timer
    if (this.#searchDebounceTimer) {
      clearTimeout(this.#searchDebounceTimer);
    }

    // Debounce search
    this.#searchDebounceTimer = setTimeout(() => {
      this._productsSearch = value;
      this._productsPage = 1;
      this._loadWarehouseProducts();
    }, 300);
  }

  private _handleProductsPageChange(e: CustomEvent<PageChangeEventDetail>): void {
    this._productsPage = e.detail.page;
    this._loadWarehouseProducts();
  }

  private _getProductsPaginationState(): PaginationState {
    return {
      page: this._productsPage,
      pageSize: this._productsPageSize,
      totalItems: this._productsTotalItems,
      totalPages: this._productsTotalPages,
    };
  }

  private _handleOptionRowKeydown(e: KeyboardEvent, option: ShippingOptionDto): void {
    if (e.key !== "Enter" && e.key !== " ") return;
    e.preventDefault();
    this._openShippingOptionModal(option);
  }

  private _handleProductSelectionChange(e: CustomEvent<ProductSelectionChangeEventDetail>): void {
    this._selectedProductIds = e.detail.selectedIds;
  }

  private async _handleAddProducts(): Promise<void> {
    if (!this.#modalManager || !this._warehouse?.id) return;

    // Get existing product IDs to exclude
    const existingIds = this._warehouseProducts.map(p => p.productRootId);

    const modal = this.#modalManager.open(this, MERCHELLO_PRODUCT_PICKER_MODAL, {
      data: {
        config: {
          currencySymbol: getCurrencySymbol(),
          propertyEditorMode: true,
          showAddons: false,
          selectRoots: true, // Select product roots directly, not variants
          excludeProductIds: existingIds,
        },
      },
    });

    const result = await modal.onSubmit().catch(() => undefined);
    if (!this.#isConnected) return;

    if (result?.selections?.length) {
      // Get unique product root IDs from selections
      const productRootIds = [...new Set(result.selections.map(s => s.productRootId))];

      const { error } = await MerchelloApi.addProductsToWarehouse(this._warehouse.id, productRootIds);

      if (!this.#isConnected) return;

      if (error) {
        this.#notificationContext?.peek("danger", {
          data: { headline: "Failed to add products", message: error.message }
        });
        return;
      }

      this.#notificationContext?.peek("positive", {
        data: {
          headline: "Products added",
          message: `${productRootIds.length} product${productRootIds.length === 1 ? "" : "s"} added to warehouse`,
        },
      });

      // Reload products list
      this._selectedProductIds = [];
      this._loadWarehouseProducts();
    }
  }

  private async _handleRemoveSelectedProducts(): Promise<void> {
    if (!this._warehouse?.id || this._selectedProductIds.length === 0) return;

    const modalContext = this.#modalManager?.open(this, UMB_CONFIRM_MODAL, {
      data: {
        headline: "Remove Products",
        content: `Remove ${this._selectedProductIds.length} product${this._selectedProductIds.length === 1 ? "" : "s"} from this warehouse? Stock records for ${this._selectedProductIds.length === 1 ? "this product" : "these products"} at this warehouse will also be removed.`,
        confirmLabel: "Remove",
        color: "danger",
      },
    });

    try {
      await modalContext?.onSubmit();
    } catch {
      return; // User cancelled
    }
    if (!this.#isConnected) return;

    this._isRemovingProducts = true;

    const { error } = await MerchelloApi.removeProductsFromWarehouse(
      this._warehouse.id,
      this._selectedProductIds
    );

    if (!this.#isConnected) return;

    this._isRemovingProducts = false;

    if (error) {
      this.#notificationContext?.peek("danger", {
        data: { headline: "Failed to remove products", message: error.message }
      });
      return;
    }

    this.#notificationContext?.peek("positive", {
      data: {
        headline: "Products removed",
        message: `${this._selectedProductIds.length} product${this._selectedProductIds.length === 1 ? "" : "s"} removed from warehouse`,
      },
    });

    // Clear selection and reload
    this._selectedProductIds = [];
    this._loadWarehouseProducts();
  }

  private _mapToProductTableFormat(): ProductListItemDto[] {
    // ProductListItemDto is now returned directly from API - no mapping needed
    return this._warehouseProducts;
  }

  // Inventory & Ledger handlers
  private async _loadInventoryTabData(): Promise<void> {
    await Promise.all([
      this._loadWarehouseInventory(),
      this._loadInventoryMovements(),
      this._loadAllWarehouses(),
    ]);
  }

  private async _loadAllWarehouses(): Promise<void> {
    const { data } = await MerchelloApi.getWarehousesList();
    if (!this.#isConnected) return;
    this._allWarehouses = data ?? [];
  }

  private async _loadWarehouseInventory(): Promise<void> {
    if (!this._warehouse?.id) return;
    this._isLoadingInventory = true;
    const { data, error } = await MerchelloApi.getWarehouseInventory(
      this._warehouse.id,
      this._inventoryPage,
      this._inventoryPageSize,
      this._inventorySearch || undefined,
      this._inventoryLowStockOnly
    );
    if (!this.#isConnected) return;
    this._isLoadingInventory = false;
    this._inventoryLoaded = true;

    if (error) {
      this.#notificationContext?.peek("danger", {
        data: { headline: "Failed to load inventory", message: error.message },
      });
      return;
    }

    if (data) {
      this._inventoryItems = data.items;
      this._inventoryTotalItems = data.totalItems;
      this._inventoryTotalPages = data.totalPages;
    }
  }

  private async _loadInventoryMovements(): Promise<void> {
    if (!this._warehouse?.id) return;
    this._isLoadingMovements = true;
    const { data, error } = await MerchelloApi.getWarehouseStockMovements(
      this._warehouse.id,
      this._movementsPage,
      this._movementsPageSize
    );
    if (!this.#isConnected) return;
    this._isLoadingMovements = false;

    if (error) {
      this.#notificationContext?.peek("danger", {
        data: { headline: "Failed to load movement ledger", message: error.message },
      });
      return;
    }

    if (data) {
      this._movements = data.items;
      this._movementsTotalItems = data.totalItems;
      this._movementsTotalPages = data.totalPages;
    }
  }

  private _handleInventorySearchInput(e: Event): void {
    const value = (e.target as HTMLInputElement).value;
    if (this.#searchDebounceTimer) {
      clearTimeout(this.#searchDebounceTimer);
    }
    this.#searchDebounceTimer = setTimeout(() => {
      this._inventorySearch = value;
      this._inventoryPage = 1;
      void this._loadWarehouseInventory();
    }, 300);
  }

  private _handleInventoryLowStockToggle(e: Event): void {
    this._inventoryLowStockOnly = (e.target as HTMLInputElement).checked;
    this._inventoryPage = 1;
    void this._loadWarehouseInventory();
  }

  private _handleInventoryPageChange(e: CustomEvent<PageChangeEventDetail>): void {
    this._inventoryPage = e.detail.page;
    void this._loadWarehouseInventory();
  }

  private _handleMovementsPageChange(e: CustomEvent<PageChangeEventDetail>): void {
    this._movementsPage = e.detail.page;
    void this._loadInventoryMovements();
  }

  private _openAdjustStock(item: WarehouseInventoryItemDto): void {
    this._activeStockAction = { mode: "adjust", item };
    this._stockDeltaInput = "";
    this._stockReasonInput = "";
  }

  private _openTransferStock(item: WarehouseInventoryItemDto): void {
    const destinations = this._allWarehouses.filter((w) => w.id !== this._warehouse?.id);
    this._activeStockAction = { mode: "transfer", item };
    this._transferDestinationId = destinations[0]?.id ?? "";
    this._transferQuantityInput = "1";
    this._stockReasonInput = "";
  }

  private _closeStockAction(): void {
    this._activeStockAction = null;
    this._stockDeltaInput = "";
    this._stockReasonInput = "";
    this._transferQuantityInput = "1";
  }

  private _getTransferDestinationOptions(): SelectOption[] {
    const destinations = this._allWarehouses.filter((w) => w.id !== this._warehouse?.id);
    return destinations.map((w) => ({
      name: w.name || w.code || w.id,
      value: w.id,
      selected: w.id === this._transferDestinationId,
    }));
  }

  private async _submitStockAction(): Promise<void> {
    if (!this._warehouse?.id || !this._activeStockAction) return;

    const { mode, item } = this._activeStockAction;
    this._isSubmittingStockAction = true;

    if (mode === "adjust") {
      const adjustment = Number.parseInt(this._stockDeltaInput, 10);
      if (!Number.isInteger(adjustment) || adjustment === 0) {
        this._isSubmittingStockAction = false;
        this.#notificationContext?.peek("warning", {
          data: { headline: "Invalid adjustment", message: "Enter a non-zero whole number (e.g., 10 or -5)." },
        });
        return;
      }

      const { error } = await MerchelloApi.adjustWarehouseStock(this._warehouse.id, {
        productId: item.productId,
        adjustment,
        reason: this._stockReasonInput.trim() || null,
      });
      if (!this.#isConnected) return;
      this._isSubmittingStockAction = false;

      if (error) {
        this.#notificationContext?.peek("danger", {
          data: { headline: "Stock adjustment failed", message: error.message },
        });
        return;
      }

      this.#notificationContext?.peek("positive", {
        data: { headline: "Stock adjusted", message: `Adjusted ${item.sku || item.productName || "item"} by ${adjustment > 0 ? `+${adjustment}` : adjustment}.` },
      });
    } else {
      const quantity = Number.parseInt(this._transferQuantityInput, 10);
      if (!Number.isInteger(quantity) || quantity <= 0 || !this._transferDestinationId) {
        this._isSubmittingStockAction = false;
        this.#notificationContext?.peek("warning", {
          data: { headline: "Invalid transfer", message: "Select a destination warehouse and enter a positive whole number." },
        });
        return;
      }

      const { error } = await MerchelloApi.transferWarehouseStock({
        productId: item.productId,
        fromWarehouseId: this._warehouse.id,
        toWarehouseId: this._transferDestinationId,
        quantity,
        reason: this._stockReasonInput.trim() || null,
      });
      if (!this.#isConnected) return;
      this._isSubmittingStockAction = false;

      if (error) {
        this.#notificationContext?.peek("danger", {
          data: { headline: "Stock transfer failed", message: error.message },
        });
        return;
      }

      this.#notificationContext?.peek("positive", {
        data: { headline: "Stock transferred", message: `Transferred ${quantity} unit(s) of ${item.sku || item.productName || "item"}.` },
      });
    }

    this._closeStockAction();
    this._movementsPage = 1;
    await Promise.all([this._loadWarehouseInventory(), this._loadInventoryMovements()]);
  }

  // Validation helpers
  private _isFieldEmpty(value: string | undefined | null): boolean {
    return !value || value.trim() === "";
  }

  // Render methods
  private _renderLoadingState(): unknown {
    return html`<div class="loading"><uui-loader></uui-loader></div>`;
  }

  private _renderGeneralTab(): unknown {
    const isAddressOneInvalid = this._hasAttemptedSave && this._isFieldEmpty(this._formData.address?.addressOne);
    const isTownCityInvalid = this._hasAttemptedSave && this._isFieldEmpty(this._formData.address?.townCity);
    const isPostalCodeInvalid = this._hasAttemptedSave && this._isFieldEmpty(this._formData.address?.postalCode);
    const isCountryInvalid = this._hasAttemptedSave && this._isFieldEmpty(this._formData.address?.countryCode);

    return html`
      <div class="tab-content">
        <!-- Basic Info Section -->
        <uui-box headline="Basic Information">
          <div class="property-grid">
            <div class="property-grid-item">
              <umb-property-layout
                label="Code"
                description="Optional internal code for warehouse operations."
                orientation="vertical">
                <uui-input
                  slot="editor"
                  type="text"
                  maxlength="100"
                  .value=${this._formData.code || ""}
                  @input=${(e: Event) => this._handleInputChange("code", (e.target as HTMLInputElement).value)}
                  placeholder="MAIN-01"
                  label="Warehouse code">
                </uui-input>
              </umb-property-layout>
            </div>

            <div class="property-grid-item">
              <umb-property-layout
                label="Supplier"
                description="Optional supplier linked to this warehouse."
                orientation="vertical">
                <uui-select
                  slot="editor"
                  label="Supplier"
                  .options=${this._getSupplierOptions()}
                  @change=${this._handleSupplierChange}>
                </uui-select>
              </umb-property-layout>
            </div>

            <div class="property-grid-item full-width">
              <umb-property-layout
                label="Fulfilment Provider Override"
                description="Optional override of the supplier default fulfilment provider."
                orientation="vertical">
                <uui-select
                  slot="editor"
                  label="Fulfilment provider"
                  .options=${this._getFulfilmentProviderOptions()}
                  @change=${this._handleFulfilmentProviderChange}>
                </uui-select>
              </umb-property-layout>
            </div>
          </div>
        </uui-box>

        <!-- Address Section -->
        <uui-box headline="Shipping Origin Address">
          <p class="section-hint">This address is used as the origin for shipping calculations.</p>
          <div class="property-grid">
            <div class="property-grid-item">
              <umb-property-layout label="Contact Name" orientation="vertical">
                <uui-input
                  slot="editor"
                  type="text"
                  .value=${this._formData.address?.name || ""}
                  @input=${(e: Event) => this._handleAddressChange("name", (e.target as HTMLInputElement).value)}
                  label="Contact name">
                </uui-input>
              </umb-property-layout>
            </div>

            <div class="property-grid-item">
              <umb-property-layout label="Company" orientation="vertical">
                <uui-input
                  slot="editor"
                  type="text"
                  .value=${this._formData.address?.company || ""}
                  @input=${(e: Event) => this._handleAddressChange("company", (e.target as HTMLInputElement).value)}
                  label="Company name">
                </uui-input>
              </umb-property-layout>
            </div>

            <div class="property-grid-item full-width">
              <umb-property-layout
                label="Address Line 1"
                ?mandatory=${true}
                ?invalid=${isAddressOneInvalid}
                orientation="vertical">
                <uui-input
                  slot="editor"
                  type="text"
                  .value=${this._formData.address?.addressOne || ""}
                  @input=${(e: Event) => this._handleAddressChange("addressOne", (e.target as HTMLInputElement).value)}
                  label="Address line 1">
                </uui-input>
              </umb-property-layout>
            </div>

            <div class="property-grid-item full-width">
              <umb-property-layout label="Address Line 2" orientation="vertical">
                <uui-input
                  slot="editor"
                  type="text"
                  .value=${this._formData.address?.addressTwo || ""}
                  @input=${(e: Event) => this._handleAddressChange("addressTwo", (e.target as HTMLInputElement).value)}
                  label="Address line 2">
                </uui-input>
              </umb-property-layout>
            </div>

            <div class="property-grid-item">
              <umb-property-layout
                label="Town/City"
                ?mandatory=${true}
                ?invalid=${isTownCityInvalid}
                orientation="vertical">
                <uui-input
                  slot="editor"
                  type="text"
                  .value=${this._formData.address?.townCity || ""}
                  @input=${(e: Event) => this._handleAddressChange("townCity", (e.target as HTMLInputElement).value)}
                  label="Town or city">
                </uui-input>
              </umb-property-layout>
            </div>

            <div class="property-grid-item">
              <umb-property-layout label="County/State" orientation="vertical">
                <uui-input
                  slot="editor"
                  type="text"
                  .value=${this._formData.address?.countyState || ""}
                  @input=${(e: Event) => this._handleAddressChange("countyState", (e.target as HTMLInputElement).value)}
                  label="County or state">
                </uui-input>
              </umb-property-layout>
            </div>

            <div class="property-grid-item">
              <umb-property-layout
                label="Postal Code"
                ?mandatory=${true}
                ?invalid=${isPostalCodeInvalid}
                orientation="vertical">
                <uui-input
                  slot="editor"
                  type="text"
                  .value=${this._formData.address?.postalCode || ""}
                  @input=${(e: Event) => this._handleAddressChange("postalCode", (e.target as HTMLInputElement).value)}
                  label="Postal code">
                </uui-input>
              </umb-property-layout>
            </div>

            <div class="property-grid-item">
              <umb-property-layout
                label="Country"
                ?mandatory=${true}
                ?invalid=${isCountryInvalid}
                orientation="vertical">
                <uui-select
                  slot="editor"
                  label="Country"
                  .options=${this._getCountryOptions()}
                  @change=${this._handleCountryChange}>
                </uui-select>
              </umb-property-layout>
            </div>

            <div class="property-grid-item">
              <umb-property-layout label="Email" orientation="vertical">
                <uui-input
                  slot="editor"
                  type="email"
                  .value=${this._formData.address?.email || ""}
                  @input=${(e: Event) => this._handleAddressChange("email", (e.target as HTMLInputElement).value)}
                  label="Email">
                </uui-input>
              </umb-property-layout>
            </div>

            <div class="property-grid-item">
              <umb-property-layout label="Phone" orientation="vertical">
                <uui-input
                  slot="editor"
                  type="tel"
                  .value=${this._formData.address?.phone || ""}
                  @input=${(e: Event) => this._handleAddressChange("phone", (e.target as HTMLInputElement).value)}
                  label="Phone">
                </uui-input>
              </umb-property-layout>
            </div>
          </div>
        </uui-box>

        ${this._renderValidationSummary()}
      </div>
    `;
  }

  private _renderValidationSummary(): unknown {
    if (!this._hasAttemptedSave) return nothing;
    const issues: string[] = [];

    if (this._isFieldEmpty(this._formData.name)) {
      issues.push("Warehouse name is required");
    }
    if (this._isFieldEmpty(this._formData.address?.addressOne)) {
      issues.push("Address line 1 is required");
    }
    if (this._isFieldEmpty(this._formData.address?.townCity)) {
      issues.push("Town/City is required");
    }
    if (this._isFieldEmpty(this._formData.address?.postalCode)) {
      issues.push("Postal code is required");
    }
    if (this._isFieldEmpty(this._formData.address?.countryCode)) {
      issues.push("Country is required");
    }

    if (issues.length === 0) return nothing;

    return html`
      <div class="validation-summary">
        <uui-icon name="icon-alert"></uui-icon>
        <div>
          <strong>Please complete the following:</strong>
          <ul>
            ${issues.map((issue) => html`<li>${issue}</li>`)}
          </ul>
        </div>
      </div>
    `;
  }

  private _renderRegionsTab(): unknown {
    const regions = this._warehouse?.serviceRegions ?? [];
    const isNew = this.#workspaceContext?.isNew ?? true;
    const canWriteSettings = this.#permissions.has(MERCHELLO_PERMISSIONS.settingsWrite);

    return html`
      <div class="tab-content">
        ${isNew
          ? html`
              <div class="info-banner warning">
                <uui-icon name="icon-alert"></uui-icon>
                <span>Save the warehouse first before adding service regions.</span>
              </div>
            `
          : nothing}

        ${!isNew && regions.length === 0
          ? html`
              <div class="info-banner warning">
                <uui-icon name="icon-alert"></uui-icon>
                <span>This warehouse has no service regions and won't ship anywhere. Add regions to define where this warehouse can fulfill orders.</span>
              </div>
            `
          : nothing}

        <div class="section-header">
          <h3>Service Regions</h3>
          ${canWriteSettings
            ? html`
                <uui-button
                  look="primary"
                  color="positive"
                  label="Add Region"
                  ?disabled=${isNew}
                  @click=${() => this._openServiceRegionModal()}>
                  Add Region
                </uui-button>
              `
            : nothing}
        </div>

        ${regions.length > 0
          ? html`
              <div class="table-container">
                <uui-table class="data-table">
                  <uui-table-head>
                    <uui-table-head-cell>Region</uui-table-head-cell>
                    <uui-table-head-cell>Mode</uui-table-head-cell>
                    ${canWriteSettings
                      ? html`<uui-table-head-cell class="actions-header">Actions</uui-table-head-cell>`
                      : nothing}
                  </uui-table-head>
                  ${regions.map((region) => this._renderRegionRow(region, canWriteSettings))}
                </uui-table>
              </div>
            `
          : !isNew
            ? html`
                <div class="empty-state">
                  <uui-icon name="icon-globe"></uui-icon>
                  <p>No service regions configured</p>
                </div>
              `
            : nothing}
      </div>
    `;
  }

  private _renderRegionRow(region: ServiceRegionDto, canWriteSettings: boolean): unknown {
    const isDeleting = this._isDeletingRegion === region.id;
    const regionLabel = region.regionDisplay || `${region.regionCode || ""} ${region.countryCode}`.trim();

    return html`
      <uui-table-row class="${region.isExcluded ? "excluded-row" : ""}">
        <uui-table-cell>${regionLabel}</uui-table-cell>
        <uui-table-cell>
          <span class="badge ${region.isExcluded ? "badge-danger" : "badge-positive"}">
            ${region.isExcluded ? "Exclude" : "Include"}
          </span>
        </uui-table-cell>
        ${canWriteSettings
          ? html`
              <uui-table-cell class="actions-cell">
                <uui-button
                  look="secondary"
                  compact
                  label=${`Edit ${regionLabel}`}
                  @click=${() => this._openServiceRegionModal(region)}>
                  <uui-icon name="icon-edit"></uui-icon>
                </uui-button>
                <uui-button
                  look="secondary"
                  color="danger"
                  compact
                  label=${`Delete ${regionLabel}`}
                  ?disabled=${isDeleting}
                  @click=${(e: Event) => this._handleDeleteRegion(e, region)}>
                  <uui-icon name="${isDeleting ? "icon-hourglass" : "icon-trash"}"></uui-icon>
                </uui-button>
              </uui-table-cell>
            `
          : nothing}
      </uui-table-row>
    `;
  }

  private _renderOptionsTab(): unknown {
    const isNew = this.#workspaceContext?.isNew ?? true;
    const hasLiveRateOptions = this._shippingOptions.some(o => o.usesLiveRates);

    return html`
      <div class="tab-content">
        ${isNew
          ? html`
              <div class="info-banner warning">
                <uui-icon name="icon-alert"></uui-icon>
                <span>Save the warehouse first before adding shipping options.</span>
              </div>
            `
          : nothing}

        ${!isNew && this._shippingOptions.length === 0
          ? html`
              <div class="info-banner info">
                <uui-icon name="icon-info"></uui-icon>
                <div>
                  <strong>Configure Shipping Methods</strong>
                  <p>Add shipping options to enable delivery for products from this warehouse. You can:</p>
                  <ul>
                    <li><strong>Flat Rate</strong> - Set manual prices per destination</li>
                    <li><strong>FedEx/UPS</strong> - Get live rates from carrier APIs (requires provider setup in Settings)</li>
                  </ul>
                </div>
              </div>
            `
          : nothing}

        <!-- Help text for existing options -->
        ${!isNew && this._shippingOptions.length > 0
          ? html`
              <p class="section-description">
                These shipping methods are available for products shipped from this warehouse.
                ${hasLiveRateOptions
                  ? "Live rate options fetch real-time prices from the carrier's API."
                  : "Add more options or configure external providers for live rates."}
              </p>
            `
          : nothing}

        <div class="section-header">
          <h3>Shipping Options</h3>
          ${this.#permissions.has(MERCHELLO_PERMISSIONS.settingsWrite)
            ? html`
                <uui-button
                  look="primary"
                  color="positive"
                  label="Add Shipping Option"
                  ?disabled=${isNew}
                  @click=${() => this._openShippingOptionModal()}>
                  Add Shipping Option
                </uui-button>
              `
            : nothing}
        </div>

        ${this._shippingOptions.length > 0
          ? html`
              <div class="table-container">
                <uui-table class="data-table">
                  <uui-table-head>
                    <uui-table-head-cell>Provider</uui-table-head-cell>
                    <uui-table-head-cell>Name</uui-table-head-cell>
                    <uui-table-head-cell>Delivery Time</uui-table-head-cell>
                    <uui-table-head-cell>Cost</uui-table-head-cell>
                    <uui-table-head-cell>Status</uui-table-head-cell>
                    ${this.#permissions.has(MERCHELLO_PERMISSIONS.settingsWrite)
                      ? html`<uui-table-head-cell class="actions-header">Actions</uui-table-head-cell>`
                      : nothing}
                  </uui-table-head>
                  ${this._shippingOptions.map((option) => this._renderOptionRow(option))}
                </uui-table>
              </div>
            `
          : !isNew
            ? html`
                <div class="empty-state">
                  <uui-icon name="icon-truck"></uui-icon>
                  <p>No shipping options configured</p>
                </div>
              `
            : nothing}
      </div>
    `;
  }

  private _renderOptionRow(option: ShippingOptionDto): unknown {
    const isDeleting = this._isDeletingOption === option.id;
    const isLiveRates = option.usesLiveRates;

    // Build delivery time description from daysFrom/daysTo
    const deliveryTime = option.isNextDay
      ? "Next Day"
      : option.daysFrom === option.daysTo
        ? `${option.daysFrom} ${option.daysFrom === 1 ? "day" : "days"}`
        : `${option.daysFrom}-${option.daysTo} days`;

    // Display cost info - for live rate providers show "Live Rates", otherwise show fixed cost or location-based
    let costDisplay: string;
    if (isLiveRates) {
      costDisplay = "Live Rates";
    } else if (option.fixedCost != null) {
      costDisplay = formatCurrency(option.fixedCost);
    } else if (option.costCount > 0) {
      costDisplay = `${option.costCount} ${option.costCount === 1 ? "location" : "locations"}`;
    } else {
      costDisplay = "-";
    }

    const optionLabel = option.name || "Unnamed";
    const canWriteSettings = this.#permissions.has(MERCHELLO_PERMISSIONS.settingsWrite);

    return html`
      <uui-table-row
        class=${canWriteSettings ? "clickable" : ""}
        tabindex=${canWriteSettings ? "0" : "-1"}
        @click=${canWriteSettings ? () => this._openShippingOptionModal(option) : nothing}
        @keydown=${canWriteSettings ? (e: KeyboardEvent) => this._handleOptionRowKeydown(e, option) : nothing}>
        <uui-table-cell>
          <span class="badge ${isLiveRates ? "badge-live" : "badge-default"}">
            ${option.providerDisplayName || option.providerKey || "Flat Rate"}
          </span>
          ${option.serviceType ? html`<span class="service-type">${option.serviceType}</span>` : nothing}
        </uui-table-cell>
        <uui-table-cell>
          <span class="option-name">${optionLabel}</span>
        </uui-table-cell>
        <uui-table-cell>${deliveryTime}</uui-table-cell>
        <uui-table-cell>${costDisplay}</uui-table-cell>
        <uui-table-cell>
          <span class="badge ${option.isEnabled ? "badge-positive" : "badge-default"}">
            ${option.isEnabled ? "Enabled" : "Disabled"}
          </span>
        </uui-table-cell>
        ${canWriteSettings
          ? html`
              <uui-table-cell class="actions-cell" @click=${(e: Event) => e.stopPropagation()}>
                <uui-button
                  look="secondary"
                  compact
                  label=${`Edit ${optionLabel}`}
                  @click=${() => this._openShippingOptionModal(option)}>
                  <uui-icon name="icon-edit"></uui-icon>
                </uui-button>
                <uui-button
                  look="secondary"
                  color="danger"
                  compact
                  label=${`Delete ${optionLabel}`}
                  ?disabled=${isDeleting}
                  @click=${(e: Event) => this._handleDeleteOption(e, option)}>
                  <uui-icon name="${isDeleting ? "icon-hourglass" : "icon-trash"}"></uui-icon>
                </uui-button>
              </uui-table-cell>
            `
          : nothing}
      </uui-table-row>
    `;
  }

  private _renderProductsTab(): unknown {
    const isNew = this.#workspaceContext?.isNew ?? true;
    const products = this._mapToProductTableFormat();
    const canManageStock = this.#permissions.hasAny([
      MERCHELLO_PERMISSIONS.settingsWrite,
      MERCHELLO_PERMISSIONS.catalogWrite,
    ]);
    const hasSelection = canManageStock && this._selectedProductIds.length > 0;

    return html`
      <div class="tab-content">
        ${isNew
          ? html`
              <div class="info-banner warning">
                <uui-icon name="icon-alert"></uui-icon>
                <span>Save the warehouse first before adding products.</span>
              </div>
            `
          : nothing}

        <div class="section-header">
          <h3>Products (${this._productsTotalItems})</h3>
          ${canManageStock
            ? html`
                <div class="header-actions">
                  ${hasSelection
                    ? html`
                        <uui-button
                          look="primary"
                          color="danger"
                          label="Remove Selected"
                          ?disabled=${isNew || this._isRemovingProducts}
                          @click=${this._handleRemoveSelectedProducts}>
                          ${this._isRemovingProducts ? "Removing..." : `Remove (${this._selectedProductIds.length})`}
                        </uui-button>
                      `
                    : nothing}
                  <uui-button
                    look="primary"
                    color="positive"
                    label="Add Products"
                    ?disabled=${isNew}
                    @click=${this._handleAddProducts}>
                    Add Products
                  </uui-button>
                </div>
              `
            : nothing}
        </div>

        ${!isNew
          ? html`
              <div class="search-bar">
                <uui-input
                  type="search"
                  placeholder="Search products..."
                  .value=${this._productsSearch}
                  @input=${this._handleProductsSearchInput}
                  label="Search products">
                  <uui-icon name="icon-search" slot="prepend"></uui-icon>
                </uui-input>
              </div>
            `
          : nothing}

        ${this._isLoadingProducts
          ? html`<div class="loading"><uui-loader></uui-loader></div>`
          : products.length > 0
            ? html`
                <merchello-product-table
                  .products=${products}
                  .columns=${["rootName", "sku", "price", "variants"]}
                  .selectable=${canManageStock}
                  .selectedIds=${canManageStock ? this._selectedProductIds : []}
                  .clickable=${true}
                  @selection-change=${this._handleProductSelectionChange}>
                </merchello-product-table>

                ${this._productsTotalPages > 1
                  ? html`
                      <merchello-pagination
                        .state=${this._getProductsPaginationState()}
                        .disabled=${this._isLoadingProducts}
                        @page-change=${this._handleProductsPageChange}>
                      </merchello-pagination>
                    `
                  : nothing}
              `
            : !isNew
              ? html`
                  <div class="empty-state">
                    <uui-icon name="icon-product"></uui-icon>
                    <p>No products assigned to this warehouse</p>
                  </div>
                `
              : nothing}
      </div>
    `;
  }

  private _renderInventoryTab(): unknown {
    const isNew = this.#workspaceContext?.isNew ?? true;
    const otherWarehouses = this._allWarehouses.filter((w) => w.id !== this._warehouse?.id);
    const canManageStock = this.#permissions.hasAny([
      MERCHELLO_PERMISSIONS.settingsWrite,
      MERCHELLO_PERMISSIONS.catalogWrite,
    ]);

    return html`
      <div class="tab-content">
        ${isNew
          ? html`
              <div class="info-banner warning">
                <uui-icon name="icon-alert"></uui-icon>
                <span>Save the warehouse first before managing stock or viewing movement history.</span>
              </div>
            `
          : html`
              <uui-box headline="Stock Levels (${this._inventoryTotalItems})">
                <div class="inventory-toolbar">
                  <uui-input
                    type="search"
                    placeholder="Search SKU or product name..."
                    .value=${this._inventorySearch}
                    @input=${this._handleInventorySearchInput}
                    label="Search warehouse inventory">
                    <uui-icon name="icon-search" slot="prepend"></uui-icon>
                  </uui-input>
                  <uui-toggle
                    label="Low stock only"
                    .checked=${this._inventoryLowStockOnly}
                    @change=${this._handleInventoryLowStockToggle}>
                    Low stock only
                  </uui-toggle>
                </div>

                ${this._activeStockAction
                  ? html`
                      <div class="stock-action-card">
                        <div class="stock-action-header">
                          <strong>
                            ${this._activeStockAction.mode === "adjust" ? "Adjust Stock" : "Transfer Stock"}:
                            ${this._activeStockAction.item.productName || this._activeStockAction.item.sku || "Variant"}
                          </strong>
                          <span class="stock-action-meta">
                            On hand: ${this._activeStockAction.item.stock} · Reserved: ${this._activeStockAction.item.reservedStock} · Available: ${this._activeStockAction.item.availableStock}
                          </span>
                        </div>
                        <div class="stock-action-fields">
                          ${this._activeStockAction.mode === "adjust"
                            ? html`
                                <uui-input
                                  type="number"
                                  step="1"
                                  placeholder="e.g. +10 or -5"
                                  .value=${this._stockDeltaInput}
                                  @input=${(e: Event) => {
                                    this._stockDeltaInput = (e.target as HTMLInputElement).value;
                                  }}
                                  label="Adjustment delta">
                                </uui-input>
                              `
                            : html`
                                <uui-select
                                  label="Destination warehouse"
                                  .options=${this._getTransferDestinationOptions()}
                                  @change=${(e: Event) => {
                                    this._transferDestinationId = (e.target as HTMLSelectElement).value;
                                  }}>
                                </uui-select>
                                <uui-input
                                  type="number"
                                  min="1"
                                  step="1"
                                  .value=${this._transferQuantityInput}
                                  @input=${(e: Event) => {
                                    this._transferQuantityInput = (e.target as HTMLInputElement).value;
                                  }}
                                  label="Transfer quantity">
                                </uui-input>
                              `}
                          <uui-input
                            type="text"
                            maxlength="500"
                            placeholder="Reason (optional, e.g. Cycle count / Supplier receipt)"
                            .value=${this._stockReasonInput}
                            @input=${(e: Event) => {
                              this._stockReasonInput = (e.target as HTMLInputElement).value;
                            }}
                            label="Reason">
                          </uui-input>
                          <div class="stock-action-buttons">
                            <uui-button
                              look="secondary"
                              label="Cancel"
                              ?disabled=${this._isSubmittingStockAction}
                              @click=${this._closeStockAction}>
                              Cancel
                            </uui-button>
                            <uui-button
                              look="primary"
                              color="positive"
                              label=${this._activeStockAction.mode === "adjust" ? "Apply Adjustment" : "Transfer Stock"}
                              ?disabled=${this._isSubmittingStockAction}
                              @click=${this._submitStockAction}>
                              ${this._isSubmittingStockAction ? "Saving..." : this._activeStockAction.mode === "adjust" ? "Apply Adjustment" : "Transfer Stock"}
                            </uui-button>
                          </div>
                        </div>
                      </div>
                    `
                  : nothing}

                ${this._isLoadingInventory
                  ? html`<div class="loading"><uui-loader></uui-loader></div>`
                  : this._inventoryItems.length > 0
                    ? html`
                        <div class="table-container">
                          <uui-table class="data-table">
                            <uui-table-head>
                              <uui-table-head-cell>Product</uui-table-head-cell>
                              <uui-table-head-cell>SKU</uui-table-head-cell>
                              <uui-table-head-cell>On Hand</uui-table-head-cell>
                              <uui-table-head-cell>Reserved</uui-table-head-cell>
                              <uui-table-head-cell>Available</uui-table-head-cell>
                              <uui-table-head-cell>Status</uui-table-head-cell>
                              ${canManageStock
                                ? html`<uui-table-head-cell class="actions-header">Actions</uui-table-head-cell>`
                                : nothing}
                            </uui-table-head>
                            ${this._inventoryItems.map(
                              (item) => html`
                                <uui-table-row>
                                  <uui-table-cell>${item.productName || "-"}</uui-table-cell>
                                  <uui-table-cell><code>${item.sku || "-"}</code></uui-table-cell>
                                  <uui-table-cell>${item.trackStock ? item.stock : "Untracked"}</uui-table-cell>
                                  <uui-table-cell>${item.trackStock ? item.reservedStock : "-"}</uui-table-cell>
                                  <uui-table-cell>${item.trackStock ? item.availableStock : "-"}</uui-table-cell>
                                  <uui-table-cell>
                                    ${!item.trackStock
                                      ? html`<span class="badge badge-default">Untracked</span>`
                                      : item.availableStock <= 0
                                        ? html`<span class="badge badge-danger">Out of Stock</span>`
                                        : item.isLowStock
                                          ? html`<span class="badge badge-warning">Low Stock</span>`
                                          : html`<span class="badge badge-positive">In Stock</span>`}
                                  </uui-table-cell>
                                  ${canManageStock
                                    ? html`
                                        <uui-table-cell class="actions-cell">
                                          <uui-button
                                            look="secondary"
                                            compact
                                            label=${`Adjust stock for ${item.sku || item.productName || "variant"}`}
                                            @click=${() => this._openAdjustStock(item)}>
                                            Adjust
                                          </uui-button>
                                          ${otherWarehouses.length > 0 && item.availableStock > 0
                                            ? html`
                                                <uui-button
                                                  look="secondary"
                                                  compact
                                                  label=${`Transfer stock for ${item.sku || item.productName || "variant"}`}
                                                  @click=${() => this._openTransferStock(item)}>
                                                  Transfer
                                                </uui-button>
                                              `
                                            : nothing}
                                        </uui-table-cell>
                                      `
                                    : nothing}
                                </uui-table-row>
                              `
                            )}
                          </uui-table>
                        </div>

                        ${this._inventoryTotalPages > 1
                          ? html`
                              <merchello-pagination
                                .state=${{
                                  page: this._inventoryPage,
                                  pageSize: this._inventoryPageSize,
                                  totalItems: this._inventoryTotalItems,
                                  totalPages: this._inventoryTotalPages,
                                }}
                                .disabled=${this._isLoadingInventory}
                                @page-change=${this._handleInventoryPageChange}>
                              </merchello-pagination>
                            `
                          : nothing}
                      `
                    : html`
                        <div class="empty-state">
                          <uui-icon name="icon-box"></uui-icon>
                          <p>No inventory records found for this warehouse</p>
                        </div>
                      `}
              </uui-box>

              <uui-box headline="Inventory Movement Ledger (${this._movementsTotalItems})">
                ${this._isLoadingMovements
                  ? html`<div class="loading"><uui-loader></uui-loader></div>`
                  : this._movements.length > 0
                    ? html`
                        <div class="table-container">
                          <uui-table class="data-table">
                            <uui-table-head>
                              <uui-table-head-cell>Date (UTC)</uui-table-head-cell>
                              <uui-table-head-cell>Product / SKU</uui-table-head-cell>
                              <uui-table-head-cell>Movement</uui-table-head-cell>
                              <uui-table-head-cell>Stock Change</uui-table-head-cell>
                              <uui-table-head-cell>Reserved Change</uui-table-head-cell>
                              <uui-table-head-cell>Reason</uui-table-head-cell>
                              <uui-table-head-cell>Actor</uui-table-head-cell>
                            </uui-table-head>
                            ${this._movements.map(
                              (m) => html`
                                <uui-table-row>
                                  <uui-table-cell>${formatDateTime(m.dateCreatedUtc)}</uui-table-cell>
                                  <uui-table-cell>
                                    <div>${m.productName || "-"}</div>
                                    ${m.sku ? html`<small class="movement-sku"><code>${m.sku}</code></small>` : nothing}
                                  </uui-table-cell>
                                  <uui-table-cell>
                                    <span class="badge badge-default">${m.movementTypeLabel}</span>
                                  </uui-table-cell>
                                  <uui-table-cell>
                                    ${m.quantityDelta !== 0
                                      ? html`
                                          <span class="${m.quantityDelta > 0 ? "delta-positive" : "delta-negative"}">
                                            ${m.quantityDelta > 0 ? `+${m.quantityDelta}` : m.quantityDelta}
                                          </span>
                                          <small class="movement-sku"> (${m.stockBefore} → ${m.stockAfter})</small>
                                        `
                                      : html`<small class="movement-sku">${m.stockAfter}</small>`}
                                  </uui-table-cell>
                                  <uui-table-cell>
                                    ${m.reservedDelta !== 0
                                      ? html`
                                          <span>${m.reservedDelta > 0 ? `+${m.reservedDelta}` : m.reservedDelta}</span>
                                          <small class="movement-sku"> (${m.reservedBefore} → ${m.reservedAfter})</small>
                                        `
                                      : html`<small class="movement-sku">${m.reservedAfter}</small>`}
                                  </uui-table-cell>
                                  <uui-table-cell>${m.reason || "-"}</uui-table-cell>
                                  <uui-table-cell>${m.actorName || "System"}</uui-table-cell>
                                </uui-table-row>
                              `
                            )}
                          </uui-table>
                        </div>

                        ${this._movementsTotalPages > 1
                          ? html`
                              <merchello-pagination
                                .state=${{
                                  page: this._movementsPage,
                                  pageSize: this._movementsPageSize,
                                  totalItems: this._movementsTotalItems,
                                  totalPages: this._movementsTotalPages,
                                }}
                                .disabled=${this._isLoadingMovements}
                                @page-change=${this._handleMovementsPageChange}>
                              </merchello-pagination>
                            `
                          : nothing}
                      `
                    : html`
                        <div class="empty-state">
                          <uui-icon name="icon-history"></uui-icon>
                          <p>No inventory movements recorded yet</p>
                        </div>
                      `}
              </uui-box>
            `}
      </div>
    `;
  }

  private _renderTabContent(): unknown {
    const activeTab = this._getActiveTab();
    switch (activeTab) {
      case "general":
        return this._renderGeneralTab();
      case "regions":
        return this._renderRegionsTab();
      case "options":
        return this._renderOptionsTab();
      case "products":
        return this._renderProductsTab();
      case "inventory":
        return this._renderInventoryTab();
      default:
        return this._renderGeneralTab();
    }
  }

  override render() {
    if (this._isLoading) {
      return this._renderLoadingState();
    }

    const isNew = this.#workspaceContext?.isNew ?? true;

    return html`
      <umb-body-layout header-fit-height main-no-padding>
        <!-- Back button -->
        <uui-button slot="header" compact href=${getWarehousesListHref()} label="Back to Warehouses" class="back-button">
          <uui-icon name="icon-arrow-left"></uui-icon>
        </uui-button>

        <!-- Header with warehouse info -->
        <div id="header" slot="header">
          <umb-icon name="icon-box"></umb-icon>
          <uui-input
            id="name-input"
            type="text"
            maxlength="250"
            .value=${this._formData.name || ""}
            @input=${(e: Event) => this._handleInputChange("name", (e.target as HTMLInputElement).value)}
            placeholder="Warehouse name"
            label="Warehouse name">
          </uui-input>
          ${!isNew ? html`
            <merchello-actions-dropdown
              category="warehouse"
              .warehouseId=${this._warehouse?.id}
            ></merchello-actions-dropdown>
          ` : nothing}
        </div>

        <!-- Inner layout with tabs -->
        <umb-body-layout header-fit-height header-no-padding>
          <!-- Error banner -->
          ${this._errorMessage
            ? html`
                <div class="error-banner" slot="header">
                  <uui-icon name="icon-alert"></uui-icon>
                  <span>${this._errorMessage}</span>
                </div>
              `
            : nothing}

          <!-- Tabs in header slot -->
          <uui-tab-group slot="header">
            <uui-tab
              label="General"
              href="${this._routerPath}/tab/general"
              ?active=${this._getActiveTab() === "general"}>
              General
            </uui-tab>
            <uui-tab
              label="Service Regions"
              href="${this._routerPath}/tab/regions"
              ?active=${this._getActiveTab() === "regions"}>
              <span class="tab-label">
                Service Regions${(this._warehouse?.serviceRegions.length ?? 0) === 0 ? html`<uui-icon name="icon-alert" class="tab-warning"></uui-icon>` : nothing}
                <span class="tab-count">(${this._warehouse?.serviceRegions.length ?? 0})</span>
              </span>
            </uui-tab>
            <uui-tab
              label="Shipping Options"
              href="${this._routerPath}/tab/options"
              ?active=${this._getActiveTab() === "options"}>
              <span class="tab-label">
                Shipping Options${(this._warehouse?.shippingOptionCount ?? 0) === 0 ? html`<uui-icon name="icon-alert" class="tab-warning"></uui-icon>` : nothing}
                <span class="tab-count">(${this._warehouse?.shippingOptionCount ?? 0})</span>
              </span>
            </uui-tab>
            <uui-tab
              label="Products"
              href="${this._routerPath}/tab/products"
              ?active=${this._getActiveTab() === "products"}>
              Products
            </uui-tab>
            <uui-tab
              label="Inventory"
              href="${this._routerPath}/tab/inventory"
              ?active=${this._getActiveTab() === "inventory"}>
              Inventory
            </uui-tab>
          </uui-tab-group>

          <!-- Hidden router slot for URL tracking -->
          <umb-router-slot
            .routes=${this._routes}
            @init=${this._onRouterInit}
            @change=${this._onRouterChange}>
          </umb-router-slot>

          <!-- Tab content -->
          <div class="tab-content">
            ${this._renderTabContent()}
          </div>
        </umb-body-layout>

        <!-- Footer -->
        <umb-footer-layout slot="footer">
          <uui-breadcrumbs>
            <uui-breadcrumb-item href=${getWarehousesListHref()}>Warehouses</uui-breadcrumb-item>
            <uui-breadcrumb-item>${this._formData.name || "New Warehouse"}</uui-breadcrumb-item>
          </uui-breadcrumbs>

          ${!isNew && this.#permissions.has(MERCHELLO_PERMISSIONS.settingsWrite)
            ? html`
                <uui-button
                  slot="actions"
                  look="secondary"
                  color="danger"
                  label="Delete"
                  @click=${this._handleDelete}>
                  Delete
                </uui-button>
              `
            : nothing}
          ${this.#permissions.has(MERCHELLO_PERMISSIONS.settingsWrite)
            ? html`
                <uui-button
                  slot="actions"
                  look="primary"
                  color="positive"
                  label="Save"
                  ?disabled=${this._isSaving}
                  @click=${this._handleSave}>
                  ${this._isSaving ? "Saving..." : "Save"}
                </uui-button>
              `
            : nothing}
        </umb-footer-layout>
      </umb-body-layout>
    `;
  }

  static override readonly styles = [
    badgeStyles,
    css`
      :host {
        display: block;
        width: 100%;
        height: 100%;
        --uui-tab-background: var(--uui-color-surface);
      }

      /* Header styling */
      .back-button {
        margin-right: var(--uui-size-space-2);
      }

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

      /* Error banner */
      .error-banner {
        display: flex;
        gap: var(--uui-size-space-3);
        align-items: center;
        padding: var(--uui-size-space-4);
        background: var(--uui-color-danger-standalone);
        color: var(--uui-color-danger-contrast);
        border-radius: var(--uui-border-radius);
        margin: var(--uui-size-space-3);
      }

      /* Tab styling */
      uui-tab-group {
        --uui-tab-divider: var(--uui-color-border);
        width: 100%;
      }

      umb-router-slot {
        display: none;
      }

      /* Breadcrumbs */
      uui-breadcrumbs {
        font-size: 0.875rem;
      }

      .tab-label {
        display: inline-flex;
        align-items: center;
        gap: var(--uui-size-space-1);
        white-space: nowrap;
      }

      .tab-warning {
        color: var(--merchello-color-warning-status-background, #8a6500);
      }

      .tab-count {
        color: var(--uui-color-text-alt);
      }

      .tab-content {
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-4);
      }

      uui-box {
        margin-bottom: var(--uui-size-space-4);
      }

      .section-hint {
        margin: 0 0 var(--uui-size-space-4) 0;
        font-size: 0.875rem;
        color: var(--uui-color-text-alt);
      }

      .property-grid {
        display: grid;
        grid-template-columns: repeat(2, 1fr);
        gap: var(--uui-size-space-4);
      }

      .property-grid-item {
        min-width: 0;
      }

      .property-grid-item.full-width {
        grid-column: 1 / -1;
      }

      .property-grid-item umb-property-layout {
        padding: 0;
      }

      .property-grid-item uui-input,
      .property-grid-item uui-select {
        width: 100%;
      }

      .validation-summary {
        display: flex;
        gap: var(--uui-size-space-3);
        padding: var(--uui-size-space-4);
        background: color-mix(in srgb, var(--uui-color-warning) 14%, var(--uui-color-surface));
        color: var(--uui-color-text);
        border: 1px solid var(--merchello-color-warning-status-background, #8a6500);
        border-left: 4px solid var(--merchello-color-warning-status-background, #8a6500);
        border-radius: var(--uui-border-radius);
      }

      .validation-summary uui-icon {
        flex-shrink: 0;
        color: var(--merchello-color-warning-status-background, #8a6500);
      }

      .validation-summary ul {
        margin: var(--uui-size-space-2) 0 0;
        padding-left: var(--uui-size-space-4);
      }

      .validation-summary li {
        font-size: 0.875rem;
      }

      .info-banner {
        display: flex;
        gap: var(--uui-size-space-3);
        align-items: flex-start;
        padding: var(--uui-size-space-4);
        background: var(--uui-color-surface-alt);
        border: 1px solid var(--uui-color-border);
        border-radius: var(--uui-border-radius);
        font-size: 0.875rem;
      }

      .info-banner.warning {
        background: color-mix(in srgb, var(--uui-color-warning) 14%, var(--uui-color-surface));
        color: var(--uui-color-text);
        border-color: var(--merchello-color-warning-status-background, #8a6500);
        border-left: 4px solid var(--merchello-color-warning-status-background, #8a6500);
      }

      .info-banner.warning uui-icon {
        flex-shrink: 0;
        color: var(--merchello-color-warning-status-background, #8a6500);
      }

      .info-banner.info {
        background: linear-gradient(
          135deg,
          var(--uui-color-surface-alt) 0%,
          var(--uui-color-surface) 100%
        );
        border-left: 4px solid var(--uui-color-interactive);
      }

      .info-banner.info strong {
        display: block;
        margin-bottom: var(--uui-size-space-2);
        color: var(--uui-color-text);
      }

      .info-banner.info p {
        margin: 0 0 var(--uui-size-space-2);
        color: var(--uui-color-text-alt);
      }

      .info-banner.info ul {
        margin: 0;
        padding-left: var(--uui-size-space-4);
      }

      .info-banner.info li {
        margin-bottom: var(--uui-size-space-1);
      }

      .section-description {
        font-size: 0.875rem;
        color: var(--uui-color-text-alt);
        margin: 0 0 var(--uui-size-space-4);
      }

      .badge-live {
        background: var(--uui-color-positive-standalone);
        color: white;
      }

      .badge-default {
        background: var(--uui-color-surface-alt);
        border: 1px solid var(--uui-color-border);
        color: var(--uui-color-text);
      }

      .service-type {
        font-size: 0.75rem;
        color: var(--uui-color-text-alt);
        display: block;
        margin-top: var(--uui-size-space-1);
      }

      .section-header {
        display: flex;
        justify-content: space-between;
        align-items: center;
      }

      .section-header h3 {
        margin: 0;
      }

      .header-actions {
        display: flex;
        gap: var(--uui-size-space-2);
        align-items: center;
      }

      .search-bar {
        margin-bottom: var(--uui-size-space-4);
      }

      .search-bar uui-input {
        width: min(100%, 360px);
      }

      .search-bar uui-icon[slot="prepend"] {
        margin-left: 2px;
      }

      .table-container {
        background: var(--uui-color-surface);
        border: 1px solid var(--uui-color-border);
        border-radius: var(--uui-border-radius);
        overflow-x: auto;
      }

      .data-table {
        width: 100%;
      }

      .data-table uui-table-head-cell,
      .data-table .badge {
        white-space: nowrap;
      }

      uui-table-row.clickable {
        cursor: pointer;
      }

      uui-table-row.clickable:hover {
        background: var(--uui-color-surface-emphasis);
      }

      uui-table-row.clickable:focus-visible {
        background: var(--uui-color-surface-emphasis);
        outline: 2px solid var(--uui-color-interactive);
        outline-offset: -2px;
      }

      uui-table-row.excluded-row {
        background: color-mix(in srgb, var(--uui-color-danger) 6%, transparent);
      }

      .option-name {
        font-weight: 500;
      }

      .actions-header {
        width: 120px;
        text-align: right;
      }

      .actions-cell {
        display: flex;
        gap: var(--uui-size-space-1);
        justify-content: flex-end;
      }

      .empty-state {
        display: flex;
        flex-direction: column;
        align-items: center;
        justify-content: center;
        padding: var(--uui-size-layout-4);
        text-align: center;
        color: var(--uui-color-text-alt);
      }

      .empty-state uui-icon {
        font-size: 3rem;
        margin-bottom: var(--uui-size-space-4);
        opacity: 0.5;
      }

      .loading {
        display: flex;
        justify-content: center;
        padding: var(--uui-size-space-6);
      }

      .inventory-toolbar {
        display: flex;
        align-items: center;
        gap: var(--uui-size-space-4);
        margin-bottom: var(--uui-size-space-4);
        flex-wrap: wrap;
      }

      .inventory-toolbar uui-input {
        flex: 1 1 260px;
        max-width: 420px;
      }

      .stock-action-card {
        padding: var(--uui-size-space-4);
        margin-bottom: var(--uui-size-space-4);
        background: var(--uui-color-surface-alt);
        border: 1px solid var(--uui-color-border);
        border-radius: var(--uui-border-radius);
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-3);
      }

      .stock-action-header {
        display: flex;
        justify-content: space-between;
        align-items: center;
        gap: var(--uui-size-space-3);
        flex-wrap: wrap;
      }

      .stock-action-meta,
      .movement-sku {
        color: var(--uui-color-text-alt);
        font-size: var(--uui-type-small-size);
      }

      .stock-action-fields {
        display: flex;
        align-items: center;
        gap: var(--uui-size-space-3);
        flex-wrap: wrap;
      }

      .stock-action-fields uui-input[type="text"] {
        flex: 1 1 240px;
      }

      .stock-action-buttons {
        display: flex;
        gap: var(--uui-size-space-2);
        margin-left: auto;
      }

      .delta-positive {
        color: var(--uui-color-positive);
        font-weight: 600;
      }

      .delta-negative {
        color: var(--uui-color-danger);
        font-weight: 600;
      }

      @media (max-width: 768px) {
        .property-grid {
          grid-template-columns: 1fr;
        }

        .section-header {
          flex-direction: column;
          align-items: flex-start;
          gap: var(--uui-size-space-2);
        }

        .search-bar uui-input {
          width: 100%;
        }
      }
    `,
  ];
}

export default MerchelloWarehouseDetailElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-warehouse-detail": MerchelloWarehouseDetailElement;
  }
}
