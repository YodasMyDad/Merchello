import { LitElement, html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { UMB_WORKSPACE_CONTEXT } from "@umbraco-cms/backoffice/workspace";
import type { UmbRoute, UmbRouterSlotChangeEvent, UmbRouterSlotInitEvent } from "@umbraco-cms/backoffice/router";
import { UMB_MODAL_MANAGER_CONTEXT, UMB_CONFIRM_MODAL } from "@umbraco-cms/backoffice/modal";
import type { UmbModalManagerContext } from "@umbraco-cms/backoffice/modal";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import {
  InventoryMovementType,
  type WarehouseDetailDto,
  type WarehouseListDto,
  type WarehousePickupHoursEntryDto,
  type SupplierDto,
  type CountryInfo,
  type ServiceRegionDto,
  type WarehouseInventoryItemDto,
  type InventoryMovementDto,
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
import { localizeTerm } from "@localization/utils/localize.js";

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
  #saveShortcut: MerchelloSaveShortcutController;
  #savedFormSnapshot = "";
  #isConnected = false;

  constructor() {
    super();
    this.#saveShortcut = new MerchelloSaveShortcutController(this, {
      onSave: () => this._handleSave(),
      canSave: () =>
        !this._isLoading &&
        !this._isSaving &&
        this.#permissions.has(MERCHELLO_PERMISSIONS.settingsWrite),
      isDirty: () => this._isDirty(),
      sameWorkspacePrefix: () =>
        this._warehouse?.id ? `edit/warehouses/${this._warehouse.id}` : undefined,
    });
    this.consumeContext(UMB_WORKSPACE_CONTEXT, (context) => {
      this.#workspaceContext = context as MerchelloWarehousesWorkspaceContext;
      if (this.#workspaceContext) {
        this.observe(this.#workspaceContext.warehouse, (warehouse) => {
          const previousId = this._warehouse?.id;
          this._warehouse = warehouse ?? null;
          if (warehouse) {
            this._formData = {
              ...warehouse,
              address: warehouse.address ? { ...warehouse.address } : createEmptyAddress(),
              pickupOperatingHours: warehouse.pickupOperatingHours
                ? warehouse.pickupOperatingHours.map((entry) => ({ ...entry }))
                : [],
            };
            this._captureSavedSnapshot();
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
      { name: localizeTerm(this, "merchelloCommon_none", "None"), value: "", selected: !this._formData.supplierId },
      ...this._suppliers.map((s) => ({
        name: s.name + (s.code ? ` (${s.code})` : ""),
        value: s.id,
        selected: s.id === this._formData.supplierId,
      })),
      {
        name: localizeTerm(this, "merchelloWarehouses_createSupplierOption", "+ Create Supplier..."),
        value: "__create__",
        selected: false,
      },
    ];
  }

  private _getCountryOptions(): SelectOption[] {
    return [
      {
        name: localizeTerm(this, "merchelloShipping_selectCountry", "Select country..."),
        value: "",
        selected: !this._formData.address?.countryCode,
      },
      ...this._countries.map((c) => ({
        name: c.name,
        value: c.code,
        selected: c.code === this._formData.address?.countryCode,
      })),
    ];
  }

  private _getFulfilmentProviderOptions(): SelectOption[] {
    return [
      {
        name: localizeTerm(this, "merchelloWarehouses_noneUseSupplierDefault", "None (use supplier default)"),
        value: "",
        selected: !this._formData.fulfilmentProviderConfigurationId,
      },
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

  private _buildFormSnapshot(): string {
    return JSON.stringify({
      name: (this._formData.name ?? "").trim(),
      code: (this._formData.code ?? "").trim(),
      supplierId: this._formData.supplierId ?? null,
      fulfilmentProviderConfigurationId: this._formData.fulfilmentProviderConfigurationId ?? null,
      address: this._formData.address ?? createEmptyAddress(),
      allowLocalPickup: Boolean(this._formData.allowLocalPickup),
      pickupInstructions: (this._formData.pickupInstructions ?? "").trim(),
      expectedReadyTimeLabel: (this._formData.expectedReadyTimeLabel ?? "").trim(),
      pickupOperatingHours: this._formData.pickupOperatingHours ?? [],
    });
  }

  private _captureSavedSnapshot(): void {
    this.#savedFormSnapshot = this._buildFormSnapshot();
  }

  private _isDirty(): boolean {
    if (this._isLoading || !this._warehouse) return false;
    return this._buildFormSnapshot() !== this.#savedFormSnapshot;
  }

  private async _handleSave(): Promise<void> {
    this._hasAttemptedSave = true;
    const issues = this._getValidationIssues();
    if (issues.length > 0) {
      this._errorMessage = issues[0];
      return;
    }

    this._isSaving = true;
    this._errorMessage = null;

    const isNew = this.#workspaceContext?.isNew ?? true;
    const pickupOperatingHours = this._formData.allowLocalPickup
      ? this._getEffectivePickupHours()
      : (this._formData.pickupOperatingHours ?? []);

    try {
      if (isNew) {
        // Create new warehouse
        const { data, error } = await MerchelloApi.createWarehouse({
          name: this._formData.name || "",
          code: this._formData.code,
          supplierId: this._formData.supplierId,
          fulfilmentProviderConfigurationId: this._formData.fulfilmentProviderConfigurationId,
          address: this._formData.address,
          allowLocalPickup: Boolean(this._formData.allowLocalPickup),
          pickupInstructions: this._formData.pickupInstructions ?? "",
          expectedReadyTimeLabel: this._formData.expectedReadyTimeLabel ?? "",
          pickupOperatingHours,
        });

        if (!this.#isConnected) return;

        if (error) {
          this._errorMessage = error.message;
          this.#notificationContext?.peek("danger", {
            data: {
              headline: localizeTerm(this, "merchelloWarehouses_failedToCreate", "Failed to create"),
              message:
                error.message ||
                localizeTerm(this, "merchelloWarehouses_couldNotCreateWarehouse", "Could not create warehouse"),
            },
          });
          return;
        }

        if (data) {
          this._hasAttemptedSave = false;
          this._captureSavedSnapshot();
          this.#saveShortcut.allowNextNavigation();
          // Update context and navigate to edit route using SPA navigation
          this.#workspaceContext?.updateWarehouse(data);
          replaceToWarehouseDetail(data.id);
          this.#notificationContext?.peek("positive", {
            data: {
              headline: localizeTerm(this, "merchelloWarehouses_warehouseCreatedHeadline", "Warehouse created"),
              message: localizeTerm(
                this,
                "merchelloWarehouses_warehouseCreatedMessage",
                "The warehouse has been created successfully",
              ),
            },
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
          allowLocalPickup: Boolean(this._formData.allowLocalPickup),
          pickupInstructions: this._formData.pickupInstructions ?? "",
          expectedReadyTimeLabel: this._formData.expectedReadyTimeLabel ?? "",
          pickupOperatingHours,
        });

        if (!this.#isConnected) return;

        if (error) {
          this._errorMessage = error.message;
          this.#notificationContext?.peek("danger", {
            data: {
              headline: localizeTerm(this, "merchelloCommon_failedToSave", "Failed to save changes"),
              message:
                error.message ||
                localizeTerm(this, "merchelloWarehouses_couldNotSaveChanges", "Could not save changes"),
            },
          });
          return;
        }

        if (data) {
          this._hasAttemptedSave = false;
          this._captureSavedSnapshot();
          this.#workspaceContext?.updateWarehouse(data);
          this.#notificationContext?.peek("positive", {
            data: {
              headline: localizeTerm(this, "merchelloWarehouses_changesSavedHeadline", "Changes saved"),
              message: localizeTerm(
                this,
                "merchelloWarehouses_warehouseUpdatedMessage",
                "The warehouse has been updated successfully",
              ),
            },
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

    const warehouseName =
      this._warehouse.name || localizeTerm(this, "merchelloWarehouses_unnamed", "Unnamed");
    const modalContext = this.#modalManager?.open(this, UMB_CONFIRM_MODAL, {
      data: {
        headline: localizeTerm(this, "merchelloWarehouses_deleteWarehouseHeadline", "Delete Warehouse"),
        content: localizeTerm(
          this,
          "merchelloWarehouses_deleteWarehouseConfirm",
          'Delete warehouse "%0%". This action cannot be undone.',
          warehouseName,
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

    const { error } = await MerchelloApi.deleteWarehouse(this._warehouse.id);

    if (!this.#isConnected) return;

    if (error) {
      this._errorMessage = localizeTerm(
        this,
        "merchelloWarehouses_failedToDeleteWarehouseDetail",
        "Failed to delete warehouse: %0%",
        error.message,
      );
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(this, "merchelloCommon_failedToDelete", "Failed to delete"),
          message:
            error.message ||
            localizeTerm(this, "merchelloWarehouses_couldNotDeleteWarehouse", "Could not delete warehouse"),
        },
      });
      return;
    }

    this.#notificationContext?.peek("positive", {
      data: {
        headline: localizeTerm(this, "merchelloWarehouses_warehouseDeletedHeadline", "Warehouse deleted"),
        message: localizeTerm(
          this,
          "merchelloWarehouses_warehouseDeletedMessage",
          "The warehouse has been deleted successfully",
        ),
      },
    });
    this.#saveShortcut.allowNextNavigation();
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
        headline: localizeTerm(this, "merchelloWarehouses_removeRegionHeadline", "Remove Service Region"),
        content: localizeTerm(
          this,
          "merchelloWarehouses_removeRegionConfirm",
          'Remove service region "%0%" from this warehouse.',
          regionDisplay,
        ),
        confirmLabel: localizeTerm(this, "merchelloCommon_remove", "Remove"),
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
      this._errorMessage = localizeTerm(
        this,
        "merchelloWarehouses_failedToDeleteRegionDetail",
        "Failed to delete region: %0%",
        error.message,
      );
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(this, "merchelloCommon_failedToDelete", "Failed to delete"),
          message:
            error.message ||
            localizeTerm(this, "merchelloWarehouses_couldNotDeleteRegion", "Could not delete region"),
        },
      });
      return;
    }

    this.#notificationContext?.peek("positive", {
      data: {
        headline: localizeTerm(this, "merchelloWarehouses_regionDeletedHeadline", "Region deleted"),
        message: localizeTerm(
          this,
          "merchelloWarehouses_regionDeletedMessage",
          "The service region has been removed",
        ),
      },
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
        headline: localizeTerm(this, "merchelloWarehouses_deleteOptionHeadline", "Delete Shipping Option"),
        content: localizeTerm(
          this,
          "merchelloWarehouses_deleteOptionConfirm",
          'Delete shipping option "%0%". This action cannot be undone.',
          option.name ?? "",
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

    this._isDeletingOption = option.id;

    const { error } = await MerchelloApi.deleteShippingOption(option.id);

    if (!this.#isConnected) return;

    this._isDeletingOption = null;

    if (error) {
      this._errorMessage = localizeTerm(
        this,
        "merchelloWarehouses_failedToDeleteOptionDetail",
        "Failed to delete option: %0%",
        error.message,
      );
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(this, "merchelloCommon_failedToDelete", "Failed to delete"),
          message:
            error.message ||
            localizeTerm(this, "merchelloWarehouses_couldNotDeleteOption", "Could not delete shipping option"),
        },
      });
      return;
    }

    this.#notificationContext?.peek("positive", {
      data: {
        headline: localizeTerm(this, "merchelloWarehouses_optionDeletedHeadline", "Option deleted"),
        message: localizeTerm(
          this,
          "merchelloWarehouses_optionDeletedMessage",
          "The shipping option has been removed",
        ),
      },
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
        data: {
          headline: localizeTerm(this, "merchelloWarehouses_failedToLoadProducts", "Failed to load products"),
          message: error.message,
        },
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
          data: {
            headline: localizeTerm(this, "merchelloWarehouses_failedToAddProducts", "Failed to add products"),
            message: error.message,
          },
        });
        return;
      }

      this.#notificationContext?.peek("positive", {
        data: {
          headline: localizeTerm(this, "merchelloWarehouses_productsAddedHeadline", "Products added"),
          message:
            productRootIds.length === 1
              ? localizeTerm(this, "merchelloWarehouses_productsAddedSingular", "%0% product added to warehouse", productRootIds.length)
              : localizeTerm(this, "merchelloWarehouses_productsAddedPlural", "%0% products added to warehouse", productRootIds.length),
        },
      });

      // Reload products list
      this._selectedProductIds = [];
      this._loadWarehouseProducts();
    }
  }

  private async _handleRemoveSelectedProducts(): Promise<void> {
    if (!this._warehouse?.id || this._selectedProductIds.length === 0) return;

    const selectedCount = this._selectedProductIds.length;
    const modalContext = this.#modalManager?.open(this, UMB_CONFIRM_MODAL, {
      data: {
        headline: localizeTerm(this, "merchelloWarehouses_removeProductsHeadline", "Remove Products"),
        content:
          selectedCount === 1
            ? localizeTerm(
                this,
                "merchelloWarehouses_removeProductsConfirmSingular",
                "Remove %0% product from this warehouse? Stock records for this product at this warehouse will also be removed.",
                selectedCount,
              )
            : localizeTerm(
                this,
                "merchelloWarehouses_removeProductsConfirmPlural",
                "Remove %0% products from this warehouse? Stock records for these products at this warehouse will also be removed.",
                selectedCount,
              ),
        confirmLabel: localizeTerm(this, "merchelloCommon_remove", "Remove"),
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
        data: {
          headline: localizeTerm(this, "merchelloWarehouses_failedToRemoveProducts", "Failed to remove products"),
          message: error.message,
        },
      });
      return;
    }

    this.#notificationContext?.peek("positive", {
      data: {
        headline: localizeTerm(this, "merchelloWarehouses_productsRemovedHeadline", "Products removed"),
        message:
          selectedCount === 1
            ? localizeTerm(this, "merchelloWarehouses_productsRemovedSingular", "%0% product removed from warehouse", selectedCount)
            : localizeTerm(this, "merchelloWarehouses_productsRemovedPlural", "%0% products removed from warehouse", selectedCount),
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
        data: {
          headline: localizeTerm(this, "merchelloWarehouses_failedToLoadInventory", "Failed to load inventory"),
          message: error.message,
        },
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
        data: {
          headline: localizeTerm(this, "merchelloWarehouses_failedToLoadMovements", "Failed to load movement ledger"),
          message: error.message,
        },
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
          data: {
            headline: localizeTerm(this, "merchelloWarehouses_invalidAdjustmentHeadline", "Invalid adjustment"),
            message: localizeTerm(
              this,
              "merchelloWarehouses_invalidAdjustmentMessage",
              "Enter a non-zero whole number (e.g., 10 or -5).",
            ),
          },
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
          data: {
            headline: localizeTerm(this, "merchelloWarehouses_stockAdjustmentFailed", "Stock adjustment failed"),
            message: error.message,
          },
        });
        return;
      }

      const itemLabel = item.sku || item.productName || localizeTerm(this, "merchelloWarehouses_item", "item");
      const formattedDelta = adjustment > 0 ? `+${adjustment}` : String(adjustment);
      this.#notificationContext?.peek("positive", {
        data: {
          headline: localizeTerm(this, "merchelloWarehouses_stockAdjustedHeadline", "Stock adjusted"),
          message: localizeTerm(
            this,
            "merchelloWarehouses_stockAdjustedMessage",
            "Adjusted %0% by %1%.",
            itemLabel,
            formattedDelta,
          ),
        },
      });
    } else {
      const quantity = Number.parseInt(this._transferQuantityInput, 10);
      if (!Number.isInteger(quantity) || quantity <= 0 || !this._transferDestinationId) {
        this._isSubmittingStockAction = false;
        this.#notificationContext?.peek("warning", {
          data: {
            headline: localizeTerm(this, "merchelloWarehouses_invalidTransferHeadline", "Invalid transfer"),
            message: localizeTerm(
              this,
              "merchelloWarehouses_invalidTransferMessage",
              "Select a destination warehouse and enter a positive whole number.",
            ),
          },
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
          data: {
            headline: localizeTerm(this, "merchelloWarehouses_stockTransferFailed", "Stock transfer failed"),
            message: error.message,
          },
        });
        return;
      }

      const itemLabel = item.sku || item.productName || localizeTerm(this, "merchelloWarehouses_item", "item");
      this.#notificationContext?.peek("positive", {
        data: {
          headline: localizeTerm(this, "merchelloWarehouses_stockTransferredHeadline", "Stock transferred"),
          message:
            quantity === 1
              ? localizeTerm(
                  this,
                  "merchelloWarehouses_stockTransferredSingular",
                  "Transferred %0% unit of %1%.",
                  quantity,
                  itemLabel,
                )
              : localizeTerm(
                  this,
                  "merchelloWarehouses_stockTransferredPlural",
                  "Transferred %0% units of %1%.",
                  quantity,
                  itemLabel,
                ),
        },
      });
    }

    this._closeStockAction();
    this._movementsPage = 1;
    await Promise.all([this._loadWarehouseInventory(), this._loadInventoryMovements()]);
  }

  private _formatMovementType(movement: InventoryMovementDto): string {
    switch (movement.movementType) {
      case InventoryMovementType.ManualSet:
        return localizeTerm(this, "merchelloWarehouses_movementManualSet", "Manual Set");
      case InventoryMovementType.ManualAdjustment:
        return localizeTerm(this, "merchelloWarehouses_movementManualAdjustment", "Manual Adjustment");
      case InventoryMovementType.Reserved:
        return localizeTerm(this, "merchelloWarehouses_movementReserved", "Reserved");
      case InventoryMovementType.ReservationReleased:
        return localizeTerm(this, "merchelloWarehouses_movementReservationReleased", "Reservation Released");
      case InventoryMovementType.Allocated:
        return localizeTerm(this, "merchelloWarehouses_movementAllocated", "Allocated");
      case InventoryMovementType.AllocationReversed:
        return localizeTerm(this, "merchelloWarehouses_movementAllocationReversed", "Allocation Reversed");
      case InventoryMovementType.AllocationRestoredToReservation:
        return localizeTerm(
          this,
          "merchelloWarehouses_movementAllocationRestoredToReservation",
          "Allocation Restored",
        );
      case InventoryMovementType.TransferOut:
        return localizeTerm(this, "merchelloWarehouses_movementTransferOut", "Transfer Out");
      case InventoryMovementType.TransferIn:
        return localizeTerm(this, "merchelloWarehouses_movementTransferIn", "Transfer In");
      case InventoryMovementType.FulfilmentSync:
        return localizeTerm(this, "merchelloWarehouses_movementFulfilmentSync", "Fulfilment Sync");
      default:
        return movement.movementTypeLabel;
    }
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
    const canWriteSettings = this.#permissions.has(MERCHELLO_PERMISSIONS.settingsWrite);
    const isAddressOneInvalid = this._hasAttemptedSave && this._isFieldEmpty(this._formData.address?.addressOne);
    const isTownCityInvalid = this._hasAttemptedSave && this._isFieldEmpty(this._formData.address?.townCity);
    const isPostalCodeInvalid = this._hasAttemptedSave && this._isFieldEmpty(this._formData.address?.postalCode);
    const isCountryInvalid = this._hasAttemptedSave && this._isFieldEmpty(this._formData.address?.countryCode);

    return html`
      <div class="tab-content">
        <!-- Basic Info Section -->
        <uui-box headline=${localizeTerm(this, "merchelloWarehouses_basicInformation", "Basic Information")}>
          <div class="property-grid">
            <div class="property-grid-item">
              <umb-property-layout
                label=${localizeTerm(this, "merchelloCommon_code", "Code")}
                description=${localizeTerm(this, "merchelloWarehouses_codeDescription", "Optional internal code for warehouse operations.")}
                orientation="vertical">
                <uui-input
                  slot="editor"
                  type="text"
                  maxlength="100"
                  .value=${this._formData.code || ""}
                  ?disabled=${!canWriteSettings}
                  @input=${(e: Event) => this._handleInputChange("code", (e.target as HTMLInputElement).value)}
                  placeholder="MAIN-01"
                  label=${localizeTerm(this, "merchelloWarehouses_warehouseCode", "Warehouse code")}>
                </uui-input>
              </umb-property-layout>
            </div>

            <div class="property-grid-item">
              <umb-property-layout
                label=${localizeTerm(this, "merchelloSuppliers_supplier", "Supplier")}
                description=${localizeTerm(this, "merchelloWarehouses_supplierDescription", "Optional supplier linked to this warehouse.")}
                orientation="vertical">
                <uui-select
                  slot="editor"
                  label=${localizeTerm(this, "merchelloSuppliers_supplier", "Supplier")}
                  .options=${this._getSupplierOptions()}
                  ?disabled=${!canWriteSettings}
                  @change=${this._handleSupplierChange}>
                </uui-select>
              </umb-property-layout>
            </div>

            <div class="property-grid-item full-width">
              <umb-property-layout
                label=${localizeTerm(this, "merchelloWarehouses_fulfilmentProviderOverride", "Fulfilment Provider Override")}
                description=${localizeTerm(this, "merchelloWarehouses_fulfilmentProviderOverrideDescription", "Optional override of the supplier default fulfilment provider.")}
                orientation="vertical">
                <uui-select
                  slot="editor"
                  label=${localizeTerm(this, "merchelloFulfilment_fulfilmentProvider", "Fulfilment provider")}
                  .options=${this._getFulfilmentProviderOptions()}
                  ?disabled=${!canWriteSettings}
                  @change=${this._handleFulfilmentProviderChange}>
                </uui-select>
              </umb-property-layout>
            </div>
          </div>
        </uui-box>

        <!-- Address Section -->
        <uui-box headline=${localizeTerm(this, "merchelloWarehouses_shippingOriginAddress", "Shipping Origin Address")}>
          <p class="section-hint">${localizeTerm(this, "merchelloWarehouses_shippingOriginAddressHint", "This address is used as the origin for shipping calculations.")}</p>
          <div class="property-grid">
            <div class="property-grid-item">
              <umb-property-layout label=${localizeTerm(this, "merchelloWarehouses_contactName", "Contact Name")} orientation="vertical">
                <uui-input
                  slot="editor"
                  type="text"
                  .value=${this._formData.address?.name || ""}
                  ?disabled=${!canWriteSettings}
                  @input=${(e: Event) => this._handleAddressChange("name", (e.target as HTMLInputElement).value)}
                  label=${localizeTerm(this, "merchelloWarehouses_contactName", "Contact Name")}>
                </uui-input>
              </umb-property-layout>
            </div>

            <div class="property-grid-item">
              <umb-property-layout label=${localizeTerm(this, "merchelloWarehouses_company", "Company")} orientation="vertical">
                <uui-input
                  slot="editor"
                  type="text"
                  .value=${this._formData.address?.company || ""}
                  ?disabled=${!canWriteSettings}
                  @input=${(e: Event) => this._handleAddressChange("company", (e.target as HTMLInputElement).value)}
                  label=${localizeTerm(this, "merchelloWarehouses_companyName", "Company name")}>
                </uui-input>
              </umb-property-layout>
            </div>

            <div class="property-grid-item full-width">
              <umb-property-layout
                label=${localizeTerm(this, "merchelloShipping_addressLine1", "Address Line 1")}
                ?mandatory=${true}
                ?invalid=${isAddressOneInvalid}
                orientation="vertical">
                <uui-input
                  slot="editor"
                  type="text"
                  .value=${this._formData.address?.addressOne || ""}
                  ?disabled=${!canWriteSettings}
                  @input=${(e: Event) => this._handleAddressChange("addressOne", (e.target as HTMLInputElement).value)}
                  label=${localizeTerm(this, "merchelloShipping_addressLine1", "Address Line 1")}>
                </uui-input>
              </umb-property-layout>
            </div>

            <div class="property-grid-item full-width">
              <umb-property-layout label=${localizeTerm(this, "merchelloShipping_addressLine2", "Address Line 2")} orientation="vertical">
                <uui-input
                  slot="editor"
                  type="text"
                  .value=${this._formData.address?.addressTwo || ""}
                  ?disabled=${!canWriteSettings}
                  @input=${(e: Event) => this._handleAddressChange("addressTwo", (e.target as HTMLInputElement).value)}
                  label=${localizeTerm(this, "merchelloShipping_addressLine2", "Address Line 2")}>
                </uui-input>
              </umb-property-layout>
            </div>

            <div class="property-grid-item">
              <umb-property-layout
                label=${localizeTerm(this, "merchelloCommon_city", "Town / City")}
                ?mandatory=${true}
                ?invalid=${isTownCityInvalid}
                orientation="vertical">
                <uui-input
                  slot="editor"
                  type="text"
                  .value=${this._formData.address?.townCity || ""}
                  ?disabled=${!canWriteSettings}
                  @input=${(e: Event) => this._handleAddressChange("townCity", (e.target as HTMLInputElement).value)}
                  label=${localizeTerm(this, "merchelloCommon_city", "Town / City")}>
                </uui-input>
              </umb-property-layout>
            </div>

            <div class="property-grid-item">
              <umb-property-layout label=${localizeTerm(this, "merchelloCommon_region", "County / State")} orientation="vertical">
                <uui-input
                  slot="editor"
                  type="text"
                  .value=${this._formData.address?.countyState || ""}
                  ?disabled=${!canWriteSettings}
                  @input=${(e: Event) => this._handleAddressChange("countyState", (e.target as HTMLInputElement).value)}
                  label=${localizeTerm(this, "merchelloCommon_region", "County / State")}>
                </uui-input>
              </umb-property-layout>
            </div>

            <div class="property-grid-item">
              <umb-property-layout
                label=${localizeTerm(this, "merchelloCommon_postcode", "Postcode")}
                ?mandatory=${true}
                ?invalid=${isPostalCodeInvalid}
                orientation="vertical">
                <uui-input
                  slot="editor"
                  type="text"
                  .value=${this._formData.address?.postalCode || ""}
                  ?disabled=${!canWriteSettings}
                  @input=${(e: Event) => this._handleAddressChange("postalCode", (e.target as HTMLInputElement).value)}
                  label=${localizeTerm(this, "merchelloCommon_postcode", "Postcode")}>
                </uui-input>
              </umb-property-layout>
            </div>

            <div class="property-grid-item">
              <umb-property-layout
                label=${localizeTerm(this, "merchelloCommon_country", "Country")}
                ?mandatory=${true}
                ?invalid=${isCountryInvalid}
                orientation="vertical">
                <uui-select
                  slot="editor"
                  label=${localizeTerm(this, "merchelloCommon_country", "Country")}
                  .options=${this._getCountryOptions()}
                  ?disabled=${!canWriteSettings}
                  @change=${this._handleCountryChange}>
                </uui-select>
              </umb-property-layout>
            </div>

            <div class="property-grid-item">
              <umb-property-layout label=${localizeTerm(this, "merchelloCommon_email", "Email")} orientation="vertical">
                <uui-input
                  slot="editor"
                  type="email"
                  .value=${this._formData.address?.email || ""}
                  ?disabled=${!canWriteSettings}
                  @input=${(e: Event) => this._handleAddressChange("email", (e.target as HTMLInputElement).value)}
                  label=${localizeTerm(this, "merchelloCommon_email", "Email")}>
                </uui-input>
              </umb-property-layout>
            </div>

            <div class="property-grid-item">
              <umb-property-layout label=${localizeTerm(this, "merchelloCommon_phone", "Phone")} orientation="vertical">
                <uui-input
                  slot="editor"
                  type="tel"
                  .value=${this._formData.address?.phone || ""}
                  ?disabled=${!canWriteSettings}
                  @input=${(e: Event) => this._handleAddressChange("phone", (e.target as HTMLInputElement).value)}
                  label=${localizeTerm(this, "merchelloCommon_phone", "Phone")}>
                </uui-input>
              </umb-property-layout>
            </div>
          </div>
        </uui-box>

        ${this._renderLocalPickupBox()}

        ${this._renderValidationSummary()}
      </div>
    `;
  }

  private _getEffectivePickupHours(): WarehousePickupHoursEntryDto[] {
    const existing = this._formData.pickupOperatingHours ?? [];
    const byDay = new Map<number, WarehousePickupHoursEntryDto>();
    for (const entry of existing) {
      byDay.set(entry.dayOfWeek, entry);
    }
    const dayOrder = [1, 2, 3, 4, 5, 6, 0];
    return dayOrder.map((day) => {
      const found = byDay.get(day);
      if (found) return { ...found };
      const isWeekday = day >= 1 && day <= 5;
      return {
        dayOfWeek: day,
        isOpen: isWeekday,
        openTime: isWeekday ? "09:00" : null,
        closeTime: isWeekday ? "17:00" : null,
      };
    });
  }

  private _getDayLabel(dayOfWeek: number): string {
    switch (dayOfWeek) {
      case 0: return localizeTerm(this, "merchelloCommon_sunday", "Sunday");
      case 1: return localizeTerm(this, "merchelloCommon_monday", "Monday");
      case 2: return localizeTerm(this, "merchelloCommon_tuesday", "Tuesday");
      case 3: return localizeTerm(this, "merchelloCommon_wednesday", "Wednesday");
      case 4: return localizeTerm(this, "merchelloCommon_thursday", "Thursday");
      case 5: return localizeTerm(this, "merchelloCommon_friday", "Friday");
      case 6: return localizeTerm(this, "merchelloCommon_saturday", "Saturday");
      default: return "";
    }
  }

  private _handlePickupToggle(e: Event): void {
    const checked = (e.target as HTMLInputElement).checked;
    this._formData = {
      ...this._formData,
      allowLocalPickup: checked,
      pickupOperatingHours: checked
        ? this._getEffectivePickupHours()
        : this._formData.pickupOperatingHours,
    };
  }

  private _handlePickupHoursChange(
    dayOfWeek: number,
    patch: Partial<WarehousePickupHoursEntryDto>,
  ): void {
    const current = this._getEffectivePickupHours();
    const updated = current.map((entry) =>
      entry.dayOfWeek === dayOfWeek ? { ...entry, ...patch } : entry,
    );
    this._formData = { ...this._formData, pickupOperatingHours: updated };
  }

  private _copyMondayToWeekdays(): void {
    const current = this._getEffectivePickupHours();
    const monday = current.find((e) => e.dayOfWeek === 1);
    if (!monday) return;
    const updated = current.map((entry) =>
      entry.dayOfWeek >= 1 && entry.dayOfWeek <= 5
        ? {
            ...entry,
            isOpen: monday.isOpen,
            openTime: monday.isOpen ? monday.openTime || "09:00" : null,
            closeTime: monday.isOpen ? monday.closeTime || "17:00" : null,
          }
        : entry,
    );
    this._formData = { ...this._formData, pickupOperatingHours: updated };
  }

  private _applyMondayToAllOpenDays(): void {
    const current = this._getEffectivePickupHours();
    const monday = current.find((e) => e.dayOfWeek === 1);
    const openTime = monday?.openTime || "09:00";
    const closeTime = monday?.closeTime || "17:00";
    const updated = current.map((entry) =>
      entry.isOpen ? { ...entry, openTime, closeTime } : entry,
    );
    this._formData = { ...this._formData, pickupOperatingHours: updated };
  }

  private _isPickupHoursRangeInvalid(entry: WarehousePickupHoursEntryDto): boolean {
    if (!entry.isOpen) return false;
    const open = (entry.openTime ?? "").trim();
    const close = (entry.closeTime ?? "").trim();
    if (!open || !close) return true;
    return open >= close;
  }

  private _renderLocalPickupBox(): unknown {
    const allowPickup = Boolean(this._formData.allowLocalPickup);
    const hours = this._getEffectivePickupHours();
    const canWriteSettings = this.#permissions.has(MERCHELLO_PERMISSIONS.settingsWrite);

    return html`
      <uui-box headline=${localizeTerm(this, "merchelloWarehouses_localPickupHeadline", "Click & Collect (Local Pickup)")}>
        <umb-property-layout
          label=${localizeTerm(this, "merchelloWarehouses_allowLocalPickup", "Allow local pickup")}
          description=${localizeTerm(
            this,
            "merchelloWarehouses_allowLocalPickupDescription",
            "Let shoppers select this location at checkout to collect orders in store free of charge.",
          )}>
          <uui-toggle
            slot="editor"
            label=${localizeTerm(this, "merchelloWarehouses_allowLocalPickup", "Allow local pickup")}
            ?checked=${allowPickup}
            ?disabled=${!canWriteSettings}
            @change=${this._handlePickupToggle}>
            <uui-visually-hidden>
              ${localizeTerm(this, "merchelloWarehouses_allowLocalPickup", "Allow local pickup")}
            </uui-visually-hidden>
          </uui-toggle>
        </umb-property-layout>

        ${allowPickup
          ? html`
              <umb-property-layout
                label=${localizeTerm(this, "merchelloWarehouses_expectedReadyTime", "Estimated ready time")}
                description=${localizeTerm(
                  this,
                  "merchelloWarehouses_expectedReadyTimeDescription",
                  "Shown to shoppers at checkout (e.g., Usually ready in 2 hours).",
                )}
                orientation="vertical">
                <uui-input
                  slot="editor"
                  label=${localizeTerm(this, "merchelloWarehouses_expectedReadyTime", "Estimated ready time")}
                  placeholder=${localizeTerm(this, "merchelloWarehouses_expectedReadyTimePlaceholder", "Usually ready in 2 hours")}
                  .value=${this._formData.expectedReadyTimeLabel || ""}
                  ?disabled=${!canWriteSettings}
                  @input=${(e: Event) => {
                    this._formData = {
                      ...this._formData,
                      expectedReadyTimeLabel: (e.target as HTMLInputElement).value,
                    };
                  }}>
                </uui-input>
              </umb-property-layout>

              <umb-property-layout
                label=${localizeTerm(this, "merchelloWarehouses_pickupInstructions", "Pickup instructions")}
                description=${localizeTerm(
                  this,
                  "merchelloWarehouses_pickupInstructionsDescription",
                  "Shown on checkout, order status pages, and ready-for-pickup emails (e.g., where to park or what ID to bring).",
                )}
                orientation="vertical">
                <uui-textarea
                  slot="editor"
                  label=${localizeTerm(this, "merchelloWarehouses_pickupInstructions", "Pickup instructions")}
                  placeholder=${localizeTerm(
                    this,
                    "merchelloWarehouses_pickupInstructionsPlaceholder",
                    "Bring your order confirmation email and photo ID to the main counter.",
                  )}
                  rows="3"
                  .value=${this._formData.pickupInstructions || ""}
                  ?disabled=${!canWriteSettings}
                  @input=${(e: Event) => {
                    this._formData = {
                      ...this._formData,
                      pickupInstructions: (e.target as HTMLTextAreaElement).value,
                    };
                  }}>
                </uui-textarea>
              </umb-property-layout>

              <umb-property-layout
                label=${localizeTerm(this, "merchelloWarehouses_pickupHours", "Pickup operating hours")}
                description=${localizeTerm(
                  this,
                  "merchelloWarehouses_pickupHoursDescription",
                  "Optional opening hours shown to customers selecting this pickup location.",
                )}
                orientation="vertical">
                <div slot="editor" class="pickup-hours-grid">
                  ${canWriteSettings
                    ? html`
                        <div class="pickup-hours-shortcuts">
                          <uui-button
                            look="secondary"
                            compact
                            label=${localizeTerm(this, "merchelloWarehouses_copyMondayToWeekdays", "Copy Monday to Mon–Fri")}
                            @click=${this._copyMondayToWeekdays}>
                            ${localizeTerm(this, "merchelloWarehouses_copyMondayToWeekdays", "Copy Monday to Mon–Fri")}
                          </uui-button>
                          <uui-button
                            look="secondary"
                            compact
                            label=${localizeTerm(this, "merchelloWarehouses_applyToAllOpenDays", "Apply Monday hours to all open days")}
                            @click=${this._applyMondayToAllOpenDays}>
                            ${localizeTerm(this, "merchelloWarehouses_applyToAllOpenDays", "Apply Monday hours to all open days")}
                          </uui-button>
                        </div>
                      `
                    : nothing}
                  ${hours.map(
                    (entry) => html`
                      <div class="pickup-hours-row ${this._hasAttemptedSave && this._isPickupHoursRangeInvalid(entry) ? "pickup-hours-row--invalid" : ""}">
                        <span class="pickup-day-label">${this._getDayLabel(entry.dayOfWeek)}</span>
                        <uui-toggle
                          label=${localizeTerm(
                            this,
                            "merchelloWarehouses_pickupDayOpen",
                            "Open on %0%",
                            this._getDayLabel(entry.dayOfWeek),
                          )}
                          ?checked=${entry.isOpen}
                          ?disabled=${!canWriteSettings}
                          @change=${(e: Event) => {
                            const isOpen = (e.target as HTMLInputElement).checked;
                            this._handlePickupHoursChange(entry.dayOfWeek, {
                              isOpen,
                              openTime: isOpen ? entry.openTime || "09:00" : null,
                              closeTime: isOpen ? entry.closeTime || "17:00" : null,
                            });
                          }}>
                          ${entry.isOpen
                            ? localizeTerm(this, "merchelloWarehouses_open", "Open")
                            : localizeTerm(this, "merchelloWarehouses_closed", "Closed")}
                        </uui-toggle>
                        ${entry.isOpen
                          ? html`
                              <div class="pickup-time-range">
                                <uui-input
                                  type="time"
                                  label=${localizeTerm(this, "merchelloWarehouses_openTime", "Open time")}
                                  .value=${entry.openTime || "09:00"}
                                  ?disabled=${!canWriteSettings}
                                  @input=${(e: Event) =>
                                    this._handlePickupHoursChange(entry.dayOfWeek, {
                                      openTime: (e.target as HTMLInputElement).value,
                                    })}>
                                </uui-input>
                                <span class="pickup-time-sep">&ndash;</span>
                                <uui-input
                                  type="time"
                                  label=${localizeTerm(this, "merchelloWarehouses_closeTime", "Close time")}
                                  .value=${entry.closeTime || "17:00"}
                                  ?disabled=${!canWriteSettings}
                                  @input=${(e: Event) =>
                                    this._handlePickupHoursChange(entry.dayOfWeek, {
                                      closeTime: (e.target as HTMLInputElement).value,
                                    })}>
                                </uui-input>
                              </div>
                            `
                          : nothing}
                      </div>
                    `,
                  )}
                </div>
              </umb-property-layout>
            `
          : nothing}
      </uui-box>
    `;
  }

  private _getValidationIssues(): string[] {
    const issues: string[] = [];

    if (this._isFieldEmpty(this._formData.name)) {
      issues.push(localizeTerm(this, "merchelloWarehouses_nameRequired", "Warehouse name is required"));
    }
    if (this._isFieldEmpty(this._formData.address?.addressOne)) {
      issues.push(localizeTerm(this, "merchelloWarehouses_addressLine1Required", "Address line 1 is required"));
    }
    if (this._isFieldEmpty(this._formData.address?.townCity)) {
      issues.push(localizeTerm(this, "merchelloWarehouses_cityRequired", "Town / City is required"));
    }
    if (this._isFieldEmpty(this._formData.address?.postalCode)) {
      issues.push(localizeTerm(this, "merchelloWarehouses_postcodeRequired", "Postcode is required"));
    }
    if (this._isFieldEmpty(this._formData.address?.countryCode)) {
      issues.push(localizeTerm(this, "merchelloShipping_countryRequired", "Country is required"));
    }

    if (this._formData.allowLocalPickup) {
      for (const entry of this._getEffectivePickupHours()) {
        if (this._isPickupHoursRangeInvalid(entry)) {
          issues.push(
            localizeTerm(
              this,
              "merchelloWarehouses_pickupHoursInvalidRange",
              "%0%: closing time must be later than opening time.",
              this._getDayLabel(entry.dayOfWeek),
            ),
          );
        }
      }
    }

    return issues;
  }

  private _renderValidationSummary(): unknown {
    if (!this._hasAttemptedSave) return nothing;
    const issues = this._getValidationIssues();
    if (issues.length === 0) return nothing;

    return html`
      <div class="validation-summary" role="alert">
        <uui-icon name="icon-alert"></uui-icon>
        <div>
          <strong>${localizeTerm(this, "merchelloWarehouses_validationSummaryHeadline", "Please complete the following:")}</strong>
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
                <span>${localizeTerm(this, "merchelloWarehouses_saveBeforeRegions", "Save the warehouse first before adding service regions.")}</span>
              </div>
            `
          : nothing}

        ${!isNew && regions.length === 0
          ? this._formData.allowLocalPickup
            ? html`
                <div class="info-banner info">
                  <uui-icon name="icon-store"></uui-icon>
                  <div>
                    <strong>${localizeTerm(this, "merchelloWarehouses_pickupOnlyLocationHeadline", "Pickup-only location")}</strong>
                    <p>${localizeTerm(this, "merchelloWarehouses_pickupOnlyRegionsInfo", "This location is enabled for Click & Collect (Local Pickup) and does not require shipping regions unless you also want to ship parcels from it.")}</p>
                  </div>
                </div>
              `
            : html`
                <div class="info-banner warning">
                  <uui-icon name="icon-alert"></uui-icon>
                  <span>${localizeTerm(this, "merchelloWarehouses_noRegionsWarning", "This warehouse has no service regions and won't ship anywhere. Add regions to define where this warehouse can fulfil orders.")}</span>
                </div>
              `
          : nothing}

        <div class="section-header">
          <h3>${localizeTerm(this, "merchelloWarehouses_serviceRegions", "Service Regions")}</h3>
          ${canWriteSettings
            ? html`
                <uui-button
                  look="primary"
                  color="positive"
                  label=${localizeTerm(this, "merchelloWarehouses_addRegion", "Add Region")}
                  ?disabled=${isNew}
                  @click=${() => this._openServiceRegionModal()}>
                  ${localizeTerm(this, "merchelloWarehouses_addRegion", "Add Region")}
                </uui-button>
              `
            : nothing}
        </div>

        ${regions.length > 0
          ? html`
              <div class="table-container">
                <uui-table class="data-table">
                  <uui-table-head>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloWarehouses_region", "Region")}</uui-table-head-cell>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloShipping_mode", "Mode")}</uui-table-head-cell>
                    ${canWriteSettings
                      ? html`<uui-table-head-cell class="actions-header">${localizeTerm(this, "merchelloCommon_actions", "Actions")}</uui-table-head-cell>`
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
                  <p>${localizeTerm(this, "merchelloWarehouses_noServiceRegionsConfigured", "No service regions configured")}</p>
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
            ${region.isExcluded
              ? localizeTerm(this, "merchelloWarehouses_exclude", "Exclude")
              : localizeTerm(this, "merchelloWarehouses_include", "Include")}
          </span>
        </uui-table-cell>
        ${canWriteSettings
          ? html`
              <uui-table-cell class="actions-cell">
                <uui-button
                  look="secondary"
                  compact
                  label=${localizeTerm(this, "merchelloWarehouses_editNamedItem", "Edit %0%", regionLabel)}
                  @click=${() => this._openServiceRegionModal(region)}>
                  <uui-icon name="icon-edit"></uui-icon>
                </uui-button>
                <uui-button
                  look="secondary"
                  color="danger"
                  compact
                  label=${localizeTerm(this, "merchelloWarehouses_deleteNamedItem", "Delete %0%", regionLabel)}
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
                <span>${localizeTerm(this, "merchelloWarehouses_saveBeforeOptions", "Save the warehouse first before adding shipping options.")}</span>
              </div>
            `
          : nothing}

        ${!isNew && this._shippingOptions.length === 0
          ? this._formData.allowLocalPickup
            ? html`
                <div class="info-banner info">
                  <uui-icon name="icon-store"></uui-icon>
                  <div>
                    <strong>${localizeTerm(this, "merchelloWarehouses_pickupOnlyLocationHeadline", "Pickup-only location")}</strong>
                    <p>${localizeTerm(this, "merchelloWarehouses_pickupOnlyOptionsInfo", "Shoppers can already collect orders here free of charge via Click & Collect. Add shipping options below only if this location should also ship parcels.")}</p>
                  </div>
                </div>
              `
            : html`
              <div class="info-banner info">
                <uui-icon name="icon-info"></uui-icon>
                <div>
                  <strong>${localizeTerm(this, "merchelloWarehouses_configureShippingMethodsHeadline", "Configure Shipping Methods")}</strong>
                  <p>${localizeTerm(this, "merchelloWarehouses_configureShippingMethodsIntro", "Add shipping options to enable delivery for products from this warehouse. You can:")}</p>
                  <ul>
                    <li>
                      <strong>${localizeTerm(this, "merchelloWarehouses_flatRate", "Flat Rate")}</strong> -
                      ${localizeTerm(this, "merchelloWarehouses_flatRateHelp", "Set manual prices per destination")}
                    </li>
                    <li>
                      <strong>${localizeTerm(this, "merchelloWarehouses_liveCarriersLabel", "FedEx/UPS")}</strong> -
                      ${localizeTerm(this, "merchelloWarehouses_liveCarriersHelp", "Get live rates from carrier APIs (requires provider setup in Settings)")}
                    </li>
                  </ul>
                </div>
              </div>
            `
          : nothing}

        <!-- Help text for existing options -->
        ${!isNew && this._shippingOptions.length > 0
          ? html`
              <p class="section-description">
                ${hasLiveRateOptions
                  ? localizeTerm(
                      this,
                      "merchelloWarehouses_optionsDescriptionLive",
                      "These shipping methods are available for products shipped from this warehouse. Live rate options fetch real-time prices from the carrier's API.",
                    )
                  : localizeTerm(
                      this,
                      "merchelloWarehouses_optionsDescriptionStatic",
                      "These shipping methods are available for products shipped from this warehouse. Add more options or configure external providers for live rates.",
                    )}
              </p>
            `
          : nothing}

        <div class="section-header">
          <h3>${localizeTerm(this, "merchelloWarehouses_shippingOptions", "Shipping Options")}</h3>
          ${this.#permissions.has(MERCHELLO_PERMISSIONS.settingsWrite)
            ? html`
                <uui-button
                  look="primary"
                  color="positive"
                  label=${localizeTerm(this, "merchelloShipping_addShippingOption", "Add Shipping Option")}
                  ?disabled=${isNew}
                  @click=${() => this._openShippingOptionModal()}>
                  ${localizeTerm(this, "merchelloShipping_addShippingOption", "Add Shipping Option")}
                </uui-button>
              `
            : nothing}
        </div>

        ${this._shippingOptions.length > 0
          ? html`
              <div class="table-container">
                <uui-table class="data-table">
                  <uui-table-head>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloShipping_provider", "Provider")}</uui-table-head-cell>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_name", "Name")}</uui-table-head-cell>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloShipping_deliveryTime", "Delivery Time")}</uui-table-head-cell>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloWarehouses_cost", "Cost")}</uui-table-head-cell>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_status", "Status")}</uui-table-head-cell>
                    ${this.#permissions.has(MERCHELLO_PERMISSIONS.settingsWrite)
                      ? html`<uui-table-head-cell class="actions-header">${localizeTerm(this, "merchelloCommon_actions", "Actions")}</uui-table-head-cell>`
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
                  <p>${localizeTerm(this, "merchelloWarehouses_noShippingOptionsConfigured", "No shipping options configured")}</p>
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
      ? localizeTerm(this, "merchelloShipping_nextDay", "Next Day")
      : option.daysFrom === option.daysTo
        ? option.daysFrom === 1
          ? localizeTerm(this, "merchelloShipping_daySingular", "%0% day", option.daysFrom)
          : localizeTerm(this, "merchelloShipping_dayPlural", "%0% days", option.daysFrom)
        : localizeTerm(this, "merchelloShipping_daysRange", "%0%–%1% days", option.daysFrom, option.daysTo);

    // Display cost info - for live rate providers show "Live Rates", otherwise show fixed cost or location-based
    let costDisplay: string;
    if (isLiveRates) {
      costDisplay = localizeTerm(this, "merchelloWarehouses_liveRates", "Live Rates");
    } else if (option.fixedCost != null) {
      costDisplay = formatCurrency(option.fixedCost);
    } else if (option.costCount > 0) {
      costDisplay =
        option.costCount === 1
          ? localizeTerm(this, "merchelloWarehouses_locationCountSingular", "%0% location", option.costCount)
          : localizeTerm(this, "merchelloWarehouses_locationCountPlural", "%0% locations", option.costCount);
    } else {
      costDisplay = "-";
    }

    const optionLabel = option.name || localizeTerm(this, "merchelloWarehouses_unnamed", "Unnamed");
    const canWriteSettings = this.#permissions.has(MERCHELLO_PERMISSIONS.settingsWrite);

    return html`
      <uui-table-row
        class=${canWriteSettings ? "clickable" : ""}
        tabindex=${canWriteSettings ? "0" : "-1"}
        @click=${canWriteSettings ? () => this._openShippingOptionModal(option) : nothing}
        @keydown=${canWriteSettings ? (e: KeyboardEvent) => this._handleOptionRowKeydown(e, option) : nothing}>
        <uui-table-cell>
          <span class="badge ${isLiveRates ? "badge-live" : "badge-default"}">
            ${option.providerDisplayName || option.providerKey || localizeTerm(this, "merchelloWarehouses_flatRate", "Flat Rate")}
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
            ${option.isEnabled
              ? localizeTerm(this, "merchelloCommon_enabled", "Enabled")
              : localizeTerm(this, "merchelloCommon_disabled", "Disabled")}
          </span>
        </uui-table-cell>
        ${canWriteSettings
          ? html`
              <uui-table-cell class="actions-cell" @click=${(e: Event) => e.stopPropagation()}>
                <uui-button
                  look="secondary"
                  compact
                  label=${localizeTerm(this, "merchelloWarehouses_editNamedItem", "Edit %0%", optionLabel)}
                  @click=${() => this._openShippingOptionModal(option)}>
                  <uui-icon name="icon-edit"></uui-icon>
                </uui-button>
                <uui-button
                  look="secondary"
                  color="danger"
                  compact
                  label=${localizeTerm(this, "merchelloWarehouses_deleteNamedItem", "Delete %0%", optionLabel)}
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
                <span>${localizeTerm(this, "merchelloWarehouses_saveBeforeProducts", "Save the warehouse first before adding products.")}</span>
              </div>
            `
          : nothing}

        <div class="section-header">
          <h3>${localizeTerm(this, "merchelloWarehouses_productsCountHeadline", "Products (%0%)", this._productsTotalItems)}</h3>
          ${canManageStock
            ? html`
                <div class="header-actions">
                  ${hasSelection
                    ? html`
                        <uui-button
                          look="primary"
                          color="danger"
                          label=${localizeTerm(this, "merchelloWarehouses_removeSelected", "Remove Selected")}
                          ?disabled=${isNew || this._isRemovingProducts}
                          @click=${this._handleRemoveSelectedProducts}>
                          ${this._isRemovingProducts
                            ? localizeTerm(this, "merchelloCommon_removing", "Removing...")
                            : localizeTerm(this, "merchelloWarehouses_removeCount", "Remove (%0%)", this._selectedProductIds.length)}
                        </uui-button>
                      `
                    : nothing}
                  <uui-button
                    look="primary"
                    color="positive"
                    label=${localizeTerm(this, "merchelloWarehouses_addProducts", "Add Products")}
                    ?disabled=${isNew}
                    @click=${this._handleAddProducts}>
                    ${localizeTerm(this, "merchelloWarehouses_addProducts", "Add Products")}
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
                  placeholder=${localizeTerm(this, "merchelloWarehouses_searchProductsPlaceholder", "Search products...")}
                  .value=${this._productsSearch}
                  @input=${this._handleProductsSearchInput}
                  label=${localizeTerm(this, "merchelloWarehouses_searchProducts", "Search products")}>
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
                    <uui-icon name="icon-box"></uui-icon>
                    <p>${localizeTerm(this, "merchelloWarehouses_noProductsAssigned", "No products assigned to this warehouse")}</p>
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
    const activeActionLabel = this._activeStockAction
      ? this._activeStockAction.item.productName ||
        this._activeStockAction.item.sku ||
        localizeTerm(this, "merchelloWarehouses_variant", "Variant")
      : "";

    return html`
      <div class="tab-content">
        ${isNew
          ? html`
              <div class="info-banner warning">
                <uui-icon name="icon-alert"></uui-icon>
                <span>${localizeTerm(this, "merchelloWarehouses_saveBeforeInventory", "Save the warehouse first before managing stock or viewing movement history.")}</span>
              </div>
            `
          : html`
              <uui-box headline=${localizeTerm(this, "merchelloWarehouses_stockLevelsCountHeadline", "Stock Levels (%0%)", this._inventoryTotalItems)}>
                <div class="inventory-toolbar">
                  <uui-input
                    type="search"
                    placeholder=${localizeTerm(this, "merchelloWarehouses_searchInventoryPlaceholder", "Search SKU or product name...")}
                    .value=${this._inventorySearch}
                    @input=${this._handleInventorySearchInput}
                    label=${localizeTerm(this, "merchelloWarehouses_searchInventory", "Search warehouse inventory")}>
                    <uui-icon name="icon-search" slot="prepend"></uui-icon>
                  </uui-input>
                  <uui-toggle
                    label=${localizeTerm(this, "merchelloWarehouses_lowStockOnly", "Low stock only")}
                    .checked=${this._inventoryLowStockOnly}
                    @change=${this._handleInventoryLowStockToggle}>
                    ${localizeTerm(this, "merchelloWarehouses_lowStockOnly", "Low stock only")}
                  </uui-toggle>
                </div>

                ${this._activeStockAction
                  ? html`
                      <div class="stock-action-card">
                        <div class="stock-action-header">
                          <strong>
                            ${this._activeStockAction.mode === "adjust"
                              ? localizeTerm(this, "merchelloWarehouses_adjustStockTitle", "Adjust Stock: %0%", activeActionLabel)
                              : localizeTerm(this, "merchelloWarehouses_transferStockTitle", "Transfer Stock: %0%", activeActionLabel)}
                          </strong>
                          <span class="stock-action-meta">
                            ${localizeTerm(
                              this,
                              "merchelloWarehouses_stockActionMeta",
                              "On hand: %0% · Reserved: %1% · Available: %2%",
                              this._activeStockAction.item.stock,
                              this._activeStockAction.item.reservedStock,
                              this._activeStockAction.item.availableStock,
                            )}
                          </span>
                        </div>
                        <div class="stock-action-fields">
                          ${this._activeStockAction.mode === "adjust"
                            ? html`
                                <uui-input
                                  type="number"
                                  step="1"
                                  placeholder=${localizeTerm(this, "merchelloWarehouses_adjustmentPlaceholder", "e.g. +10 or -5")}
                                  .value=${this._stockDeltaInput}
                                  @input=${(e: Event) => {
                                    this._stockDeltaInput = (e.target as HTMLInputElement).value;
                                  }}
                                  label=${localizeTerm(this, "merchelloWarehouses_adjustmentDelta", "Adjustment delta")}>
                                </uui-input>
                              `
                            : html`
                                <uui-select
                                  label=${localizeTerm(this, "merchelloWarehouses_destinationWarehouse", "Destination warehouse")}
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
                                  label=${localizeTerm(this, "merchelloWarehouses_transferQuantity", "Transfer quantity")}>
                                </uui-input>
                              `}
                          <uui-input
                            type="text"
                            maxlength="500"
                            placeholder=${localizeTerm(this, "merchelloWarehouses_reasonPlaceholder", "Reason (optional, e.g. Cycle count / Supplier receipt)")}
                            .value=${this._stockReasonInput}
                            @input=${(e: Event) => {
                              this._stockReasonInput = (e.target as HTMLInputElement).value;
                            }}
                            label=${localizeTerm(this, "merchelloWarehouses_reason", "Reason")}>
                          </uui-input>
                          <div class="stock-action-buttons">
                            <uui-button
                              look="secondary"
                              label=${localizeTerm(this, "merchelloCommon_cancel", "Cancel")}
                              ?disabled=${this._isSubmittingStockAction}
                              @click=${this._closeStockAction}>
                              ${localizeTerm(this, "merchelloCommon_cancel", "Cancel")}
                            </uui-button>
                            <uui-button
                              look="primary"
                              color="positive"
                              label=${this._activeStockAction.mode === "adjust"
                                ? localizeTerm(this, "merchelloWarehouses_applyAdjustment", "Apply Adjustment")
                                : localizeTerm(this, "merchelloWarehouses_transferStock", "Transfer Stock")}
                              ?disabled=${this._isSubmittingStockAction}
                              @click=${this._submitStockAction}>
                              ${this._isSubmittingStockAction
                                ? localizeTerm(this, "merchelloCommon_saving", "Saving...")
                                : this._activeStockAction.mode === "adjust"
                                  ? localizeTerm(this, "merchelloWarehouses_applyAdjustment", "Apply Adjustment")
                                  : localizeTerm(this, "merchelloWarehouses_transferStock", "Transfer Stock")}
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
                              <uui-table-head-cell>${localizeTerm(this, "merchelloWarehouses_product", "Product")}</uui-table-head-cell>
                              <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_sku", "SKU")}</uui-table-head-cell>
                              <uui-table-head-cell>${localizeTerm(this, "merchelloWarehouses_onHand", "On Hand")}</uui-table-head-cell>
                              <uui-table-head-cell>${localizeTerm(this, "merchelloWarehouses_reserved", "Reserved")}</uui-table-head-cell>
                              <uui-table-head-cell>${localizeTerm(this, "merchelloWarehouses_available", "Available")}</uui-table-head-cell>
                              <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_status", "Status")}</uui-table-head-cell>
                              ${canManageStock
                                ? html`<uui-table-head-cell class="actions-header">${localizeTerm(this, "merchelloCommon_actions", "Actions")}</uui-table-head-cell>`
                                : nothing}
                            </uui-table-head>
                            ${this._inventoryItems.map(
                              (item) => {
                                const variantLabel =
                                  item.sku ||
                                  item.productName ||
                                  localizeTerm(this, "merchelloWarehouses_variant", "Variant");
                                return html`
                                  <uui-table-row>
                                    <uui-table-cell>${item.productName || "-"}</uui-table-cell>
                                    <uui-table-cell><code>${item.sku || "-"}</code></uui-table-cell>
                                    <uui-table-cell>${item.trackStock ? item.stock : localizeTerm(this, "merchelloWarehouses_untracked", "Untracked")}</uui-table-cell>
                                    <uui-table-cell>${item.trackStock ? item.reservedStock : "-"}</uui-table-cell>
                                    <uui-table-cell>${item.trackStock ? item.availableStock : "-"}</uui-table-cell>
                                    <uui-table-cell>
                                      ${!item.trackStock
                                        ? html`<span class="badge badge-default">${localizeTerm(this, "merchelloWarehouses_untracked", "Untracked")}</span>`
                                        : item.availableStock <= 0
                                          ? html`<span class="badge badge-danger">${localizeTerm(this, "merchelloStatus_outOfStock", "Out of Stock")}</span>`
                                          : item.isLowStock
                                            ? html`<span class="badge badge-warning">${localizeTerm(this, "merchelloStatus_lowStock", "Low Stock")}</span>`
                                            : html`<span class="badge badge-positive">${localizeTerm(this, "merchelloStatus_inStock", "In Stock")}</span>`}
                                    </uui-table-cell>
                                    ${canManageStock
                                      ? html`
                                          <uui-table-cell class="actions-cell">
                                            <uui-button
                                              look="secondary"
                                              compact
                                              label=${localizeTerm(this, "merchelloWarehouses_adjustStockFor", "Adjust stock for %0%", variantLabel)}
                                              @click=${() => this._openAdjustStock(item)}>
                                              ${localizeTerm(this, "merchelloWarehouses_adjust", "Adjust")}
                                            </uui-button>
                                            ${otherWarehouses.length > 0 && item.availableStock > 0
                                              ? html`
                                                  <uui-button
                                                    look="secondary"
                                                    compact
                                                    label=${localizeTerm(this, "merchelloWarehouses_transferStockFor", "Transfer stock for %0%", variantLabel)}
                                                    @click=${() => this._openTransferStock(item)}>
                                                    ${localizeTerm(this, "merchelloWarehouses_transfer", "Transfer")}
                                                  </uui-button>
                                                `
                                              : nothing}
                                          </uui-table-cell>
                                        `
                                      : nothing}
                                  </uui-table-row>
                                `;
                              }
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
                          <p>${localizeTerm(this, "merchelloWarehouses_noInventoryRecords", "No inventory records found for this warehouse")}</p>
                        </div>
                      `}
              </uui-box>

              <uui-box headline=${localizeTerm(this, "merchelloWarehouses_movementLedgerCountHeadline", "Inventory Movement Ledger (%0%)", this._movementsTotalItems)}>
                ${this._isLoadingMovements
                  ? html`<div class="loading"><uui-loader></uui-loader></div>`
                  : this._movements.length > 0
                    ? html`
                        <div class="table-container">
                          <uui-table class="data-table">
                            <uui-table-head>
                              <uui-table-head-cell>${localizeTerm(this, "merchelloWarehouses_dateUtc", "Date (UTC)")}</uui-table-head-cell>
                              <uui-table-head-cell>${localizeTerm(this, "merchelloWarehouses_productSku", "Product / SKU")}</uui-table-head-cell>
                              <uui-table-head-cell>${localizeTerm(this, "merchelloWarehouses_movement", "Movement")}</uui-table-head-cell>
                              <uui-table-head-cell>${localizeTerm(this, "merchelloWarehouses_stockChange", "Stock Change")}</uui-table-head-cell>
                              <uui-table-head-cell>${localizeTerm(this, "merchelloWarehouses_reservedChange", "Reserved Change")}</uui-table-head-cell>
                              <uui-table-head-cell>${localizeTerm(this, "merchelloWarehouses_reason", "Reason")}</uui-table-head-cell>
                              <uui-table-head-cell>${localizeTerm(this, "merchelloWarehouses_actor", "Actor")}</uui-table-head-cell>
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
                                    <span class="badge badge-default">${this._formatMovementType(m)}</span>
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
                                  <uui-table-cell>${m.actorName || localizeTerm(this, "merchelloWarehouses_system", "System")}</uui-table-cell>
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
                          <p>${localizeTerm(this, "merchelloWarehouses_noMovementsYet", "No inventory movements recorded yet")}</p>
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
    const canWriteSettings = this.#permissions.has(MERCHELLO_PERMISSIONS.settingsWrite);
    const isPickupEnabled = Boolean(this._formData.allowLocalPickup);

    return html`
      <umb-body-layout header-fit-height main-no-padding>
        <!-- Back button -->
        <uui-button
          slot="header"
          compact
          href=${getWarehousesListHref()}
          label=${localizeTerm(this, "merchelloWarehouses_backToWarehouses", "Back to Warehouses")}
          class="back-button">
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
            ?disabled=${!canWriteSettings}
            @input=${(e: Event) => this._handleInputChange("name", (e.target as HTMLInputElement).value)}
            placeholder=${localizeTerm(this, "merchelloWarehouses_warehouseName", "Warehouse name")}
            label=${localizeTerm(this, "merchelloWarehouses_warehouseName", "Warehouse name")}>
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
              label=${localizeTerm(this, "merchelloWarehouses_generalTab", "General")}
              href="${this._routerPath}/tab/general"
              ?active=${this._getActiveTab() === "general"}>
              ${localizeTerm(this, "merchelloWarehouses_generalTab", "General")}
            </uui-tab>
            <uui-tab
              label=${localizeTerm(this, "merchelloWarehouses_serviceRegions", "Service Regions")}
              href="${this._routerPath}/tab/regions"
              ?active=${this._getActiveTab() === "regions"}>
              <span class="tab-label">
                ${localizeTerm(this, "merchelloWarehouses_serviceRegions", "Service Regions")}${!isPickupEnabled && (this._warehouse?.serviceRegions.length ?? 0) === 0 ? html`<uui-icon name="icon-alert" class="tab-warning"></uui-icon>` : nothing}
                <span class="tab-count">(${this._warehouse?.serviceRegions.length ?? 0})</span>
              </span>
            </uui-tab>
            <uui-tab
              label=${localizeTerm(this, "merchelloWarehouses_shippingOptions", "Shipping Options")}
              href="${this._routerPath}/tab/options"
              ?active=${this._getActiveTab() === "options"}>
              <span class="tab-label">
                ${localizeTerm(this, "merchelloWarehouses_shippingOptions", "Shipping Options")}${!isPickupEnabled && (this._warehouse?.shippingOptionCount ?? 0) === 0 ? html`<uui-icon name="icon-alert" class="tab-warning"></uui-icon>` : nothing}
                <span class="tab-count">(${this._warehouse?.shippingOptionCount ?? 0})</span>
              </span>
            </uui-tab>
            <uui-tab
              label=${localizeTerm(this, "merchello_products", "Products")}
              href="${this._routerPath}/tab/products"
              ?active=${this._getActiveTab() === "products"}>
              ${localizeTerm(this, "merchello_products", "Products")}
            </uui-tab>
            <uui-tab
              label=${localizeTerm(this, "merchelloWarehouses_inventoryTab", "Inventory")}
              href="${this._routerPath}/tab/inventory"
              ?active=${this._getActiveTab() === "inventory"}>
              ${localizeTerm(this, "merchelloWarehouses_inventoryTab", "Inventory")}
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
            <uui-breadcrumb-item href=${getWarehousesListHref()}>${localizeTerm(this, "merchello_warehouses", "Warehouses")}</uui-breadcrumb-item>
            <uui-breadcrumb-item>${this._formData.name || localizeTerm(this, "merchelloWarehouses_newWarehouse", "New Warehouse")}</uui-breadcrumb-item>
          </uui-breadcrumbs>

          ${!isNew && this.#permissions.has(MERCHELLO_PERMISSIONS.settingsWrite)
            ? html`
                <uui-button
                  slot="actions"
                  look="secondary"
                  color="danger"
                  label=${localizeTerm(this, "merchelloCommon_delete", "Delete")}
                  @click=${this._handleDelete}>
                  ${localizeTerm(this, "merchelloCommon_delete", "Delete")}
                </uui-button>
              `
            : nothing}
          ${this.#permissions.has(MERCHELLO_PERMISSIONS.settingsWrite)
            ? html`
                <uui-button
                  slot="actions"
                  look="primary"
                  color="positive"
                  label=${localizeTerm(this, "merchelloCommon_save", "Save")}
                  ?disabled=${this._isSaving}
                  @click=${this._handleSave}>
                  ${this._isSaving
                    ? localizeTerm(this, "merchelloCommon_saving", "Saving...")
                    : localizeTerm(this, "merchelloCommon_save", "Save")}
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
        margin-inline-end: var(--uui-size-space-2);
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
        border-inline-start: 4px solid var(--merchello-color-warning-status-background, #8a6500);
        border-radius: var(--uui-border-radius);
      }

      .validation-summary uui-icon {
        flex-shrink: 0;
        color: var(--merchello-color-warning-status-background, #8a6500);
      }

      .validation-summary ul {
        margin: var(--uui-size-space-2) 0 0;
        padding-inline-start: var(--uui-size-space-4);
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
        border-inline-start: 4px solid var(--merchello-color-warning-status-background, #8a6500);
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
        border-inline-start: 4px solid var(--uui-color-interactive);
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
        padding-inline-start: var(--uui-size-space-4);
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
        margin-inline-start: 2px;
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
        text-align: end;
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
        margin-inline-start: auto;
      }

      .delta-positive {
        color: var(--uui-color-positive);
        font-weight: 600;
      }

      .delta-negative {
        color: var(--uui-color-danger);
        font-weight: 600;
      }

      .pickup-hours-grid {
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-2);
      }

      .pickup-hours-shortcuts {
        display: flex;
        flex-wrap: wrap;
        gap: var(--uui-size-space-2);
        margin-bottom: var(--uui-size-space-2);
      }

      .pickup-hours-row {
        display: grid;
        grid-template-columns: 110px 110px 1fr;
        align-items: center;
        gap: var(--uui-size-space-3);
        padding: var(--uui-size-space-2) var(--uui-size-space-2);
        border-bottom: 1px solid var(--uui-color-divider);
        border-radius: var(--uui-border-radius);
      }

      .pickup-hours-row--invalid {
        background: color-mix(in srgb, var(--uui-color-danger) 8%, transparent);
        outline: 1px solid var(--uui-color-danger);
      }

      .pickup-hours-row:last-child {
        border-bottom: none;
      }

      .pickup-day-label {
        font-weight: 600;
        font-size: var(--uui-type-small-size);
      }

      .pickup-time-range {
        display: inline-flex;
        align-items: center;
        flex-wrap: wrap;
        gap: var(--uui-size-space-2);
      }

      .pickup-time-range uui-input {
        width: 120px;
      }

      .pickup-time-sep {
        color: var(--uui-color-text-alt);
      }

      @media (max-width: 768px) {
        .property-grid {
          grid-template-columns: 1fr;
        }

        .pickup-hours-row {
          grid-template-columns: 1fr;
          gap: var(--uui-size-space-2);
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
