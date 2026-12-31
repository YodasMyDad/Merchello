import { LitElement, html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import { UMB_CONFIRM_MODAL, UMB_MODAL_MANAGER_CONTEXT } from "@umbraco-cms/backoffice/modal";
import type { UmbModalManagerContext } from "@umbraco-cms/backoffice/modal";
import { MerchelloApi, type CountryDto } from "@api/merchello-api.js";
import type { CurrencyDto } from "@setup/types/setup.types.js";
import type { WarehouseListDto } from "@warehouses/types/warehouses.types.js";
import type {
  ChangeStoreMetadataDto,
  StoreDetailDto,
  StoreDomainDto,
  StoreSummaryDto,
  StoreUmbracoRootOptionDto,
  StoreUserGroupOptionDto,
} from "@stores/types/store.types.js";
import { formatStoreModeLabel, toNumericStoreMode } from "@stores/types/store.types.js";
import {
  buildDomainChanges,
  getIdChanges,
  hasIdChanges,
  mergeDomainEdits,
  toDomainDraft,
  type StoreDomainDraft,
} from "@stores/utils/store-changes.js";
import { SettingConflictError } from "@settings/types/setting-conflict-error.js";
import { acceptLiveSettings, buildSettingChanges, describeConflict } from "@settings/utils/setting-changes.js";
import { MerchelloActiveStoreController } from "@stores/controllers/active-store.controller.js";
import { ALL_STORES_TOKEN, refreshAccessibleStores, setActiveStore } from "@stores/services/active-store.store.js";
import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import { MerchelloPermissionsController } from "@permissions/controllers/permissions.controller.js";
import { MERCHELLO_PRODUCT_PICKER_MODAL } from "@shared/product-picker/product-picker-modal.token.js";
import { formatNumber } from "@shared/utils/formatting.js";
import { navigateToProviders, navigateToStoreSettings } from "@shared/utils/navigation.js";
import { merchelloTableStyles } from "@shared/styles/table.styles.js";
import { localizeTerm } from "@localization/utils/localize.js";

type DetailTab = "general" | "domains" | "catalog" | "providers";

@customElement("merchello-stores-list")
export class MerchelloStoresListElement extends UmbElementMixin(LitElement) {
  @state() private _stores: StoreSummaryDto[] = [];
  @state() private _warehouses: WarehouseListDto[] = [];
  @state() private _currencies: CurrencyDto[] = [];
  @state() private _countries: CountryDto[] = [];
  @state() private _userGroups: StoreUserGroupOptionDto[] = [];
  @state() private _umbracoRoots: StoreUmbracoRootOptionDto[] = [];
  @state() private _productInfoByRootId: Record<string, { name: string; sku?: string | null; productTypeName?: string | null }> = {};
  @state() private _selectedStore: StoreDetailDto | null = null;
  @state() private _activeTab: DetailTab = "general";
  @state() private _isLoading = true;
  @state() private _loadError: string | null = null;
  @state() private _domainsError: string | null = null;
  @state() private _isBusy = false;
  @state() private _showCreateForm = false;

  // Create Store form state
  @state() private _createName = "";
  @state() private _createKey = "";
  @state() private _createKeyManuallyEdited = false;
  @state() private _createCurrency = "USD";
  @state() private _createCountry = "US";
  @state() private _createMode: 0 | 1 = 0;
  @state() private _createCloneFromId = "";
  @state() private _createUmbracoRootKey = "";
  @state() private _createHostname = "";
  @state() private _createPathPrefix = "";

  // Selected Store editable metadata state
  @state() private _editDisplayName = "";
  @state() private _editIsActive = true;
  @state() private _editIsDefault = false;
  @state() private _editSortOrder = 0;
  @state() private _editStoreMode: 0 | 1 = 0;
  @state() private _editAllowedGroupKeys: string[] = [];

  // Domains draft state
  @state() private _editDomains: StoreDomainDraft[] = [];

  // Catalog & Warehouses draft state
  @state() private _editRestrictCatalog = false;
  @state() private _editProductRootIds: string[] = [];
  @state() private _editRestrictWarehouses = false;
  @state() private _editWarehouseIds: string[] = [];

  #notificationContext?: UmbNotificationContext;
  #modalManager?: UmbModalManagerContext;
  #permissions = new MerchelloPermissionsController(this);
  #storeController = new MerchelloActiveStoreController(this);
  #selectRequestId = 0;

  constructor() {
    super();
    this.consumeContext(UMB_NOTIFICATION_CONTEXT, (ctx) => {
      this.#notificationContext = ctx;
    });
    this.consumeContext(UMB_MODAL_MANAGER_CONTEXT, (ctx) => {
      this.#modalManager = ctx;
    });
  }

  override connectedCallback(): void {
    super.connectedCallback();
    void this._loadInitial();
  }

  private get _canWriteSettings(): boolean {
    return this.#permissions.has(MERCHELLO_PERMISSIONS.settingsWrite);
  }

  /** Creating and archiving stores and editing domains, catalogue and warehouse scoping are Administrator-only on the server. */
  private get _isAdmin(): boolean {
    return this.#permissions.isAdmin();
  }

  private get _canReadCatalog(): boolean {
    return this.#permissions.has(MERCHELLO_PERMISSIONS.catalogRead);
  }

  private get _canManageProviders(): boolean {
    return this.#permissions.has(MERCHELLO_PERMISSIONS.providersManage);
  }

  private get _activeSidebarStoreId(): string | null {
    const id = this.#storeController.activeStoreId;
    if (!id || id.toLowerCase() === ALL_STORES_TOKEN) {
      return null;
    }
    return id.toLowerCase();
  }

  private async _loadInitial(): Promise<void> {
    this._isLoading = true;
    this._loadError = null;
    const [storesResult, warehousesResult, optionsResult, currenciesResult, countriesResult] =
      await Promise.all([
        MerchelloApi.getStores(true),
        MerchelloApi.getWarehousesList(),
        MerchelloApi.getStoreManagementOptions(),
        MerchelloApi.getCurrencies(),
        MerchelloApi.getCountries(),
      ]);
    if (!this.isConnected) return;
    this._isLoading = false;

    if (storesResult.error) {
      this._loadError = storesResult.error.message;
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(this, "merchelloStatus_error", "Error"),
          message: storesResult.error.message,
        },
      });
      return;
    }

    this._stores = storesResult.data ?? [];
    this._warehouses = warehousesResult.data ?? [];
    this._userGroups = optionsResult.data?.userGroups ?? [];
    this._umbracoRoots = optionsResult.data?.umbracoRoots ?? [];
    this._currencies = currenciesResult.data ?? [];
    this._countries = countriesResult.data ?? [];

    if (this._selectedStore) {
      await this._selectStore(this._selectedStore.id, false);
    }
  }

  private _hasUnsavedInspectorChanges(): boolean {
    const store = this._selectedStore;
    if (!store) return false;

    if (this._isAdmin) {
      if (
        buildDomainChanges(store.domains ?? [], this._editDomains).length > 0 ||
        this._editRestrictCatalog !== store.restrictCatalogToAssignedProducts ||
        hasIdChanges(getIdChanges(store.assignedProductRootIds, this._editProductRootIds)) ||
        this._editRestrictWarehouses !== store.restrictWarehousesToAssigned ||
        hasIdChanges(getIdChanges(store.assignedWarehouseIds, this._editWarehouseIds))
      ) {
        return true;
      }
    }

    const metadata = this._getMetadataChanges(store);
    return (
      metadata.changes.length > 0 ||
      Boolean(metadata.addAllowedUserGroupKeys?.length) ||
      Boolean(metadata.removeAllowedUserGroupKeys?.length)
    );
  }

  private _getMetadataChanges(store: StoreDetailDto): ChangeStoreMetadataDto {
    const administratorFields = this._isAdmin
      ? { isActive: this._editIsActive, isDefault: this._editIsDefault }
      : {};
    const groups = getIdChanges(store.allowedUserGroupKeys, this._editAllowedGroupKeys);
    return {
      changes: buildSettingChanges(
        { ...store, storeMode: toNumericStoreMode(store.storeMode) },
        {
          displayName: this._editDisplayName.trim(),
          sortOrder: this._editSortOrder,
          storeMode: this._editStoreMode,
          ...administratorFields,
        },
      ),
      ...(this._isAdmin ? { addAllowedUserGroupKeys: groups.added, removeAllowedUserGroupKeys: groups.removed } : {}),
    };
  }

  private async _confirmDiscardChangesIfDirty(): Promise<boolean> {
    if (!this._hasUnsavedInspectorChanges()) {
      return true;
    }
    if (!this.#modalManager) {
      return true;
    }

    const modal = this.#modalManager.open(this, UMB_CONFIRM_MODAL, {
      data: {
        headline: localizeTerm(this, "merchelloStores_discardUnsavedHeadline", "Discard Unsaved Changes?"),
        content: localizeTerm(
          this,
          "merchelloStores_discardInspectorUnsavedContent",
          "You have unsaved changes for %0%. Continuing will discard them.",
          this._selectedStore?.displayName ?? "",
        ),
        confirmLabel: localizeTerm(this, "merchelloCommon_discardChanges", "Discard changes"),
        color: "danger",
      },
    });
    try {
      await modal.onSubmit();
      return true;
    } catch {
      return false;
    }
  }

  private async _handleRequestSelectStore(storeId: string): Promise<void> {
    if (this._selectedStore?.id.toLowerCase() === storeId.toLowerCase()) {
      return;
    }
    const ok = await this._confirmDiscardChangesIfDirty();
    if (!ok || !this.isConnected) return;
    await this._selectStore(storeId);
  }

  private async _handleRequestTabChange(nextTab: DetailTab): Promise<void> {
    if (this._activeTab === nextTab) return;
    const ok = await this._confirmDiscardChangesIfDirty();
    if (!ok || !this.isConnected) return;
    if (this._selectedStore) {
      this._hydrateDraftsFromStore(this._selectedStore);
    }
    this._activeTab = nextTab;
  }

  private async _handleCloseInspector(): Promise<void> {
    const ok = await this._confirmDiscardChangesIfDirty();
    if (!ok || !this.isConnected) return;
    this._domainsError = null;
    this._selectedStore = null;
  }

  private _hydrateDraftsFromStore(data: StoreDetailDto): void {
    this._domainsError = null;
    this._editDisplayName = data.displayName;
    this._editIsActive = data.isActive;
    this._editIsDefault = data.isDefault;
    this._editSortOrder = data.sortOrder;
    this._editStoreMode = toNumericStoreMode(data.storeMode);
    this._editAllowedGroupKeys = [...(data.allowedUserGroupKeys ?? [])];
    this._editDomains = (data.domains ?? []).map(toDomainDraft);
    this._editRestrictCatalog = data.restrictCatalogToAssignedProducts;
    this._editProductRootIds = [...(data.assignedProductRootIds ?? [])];
    this._editRestrictWarehouses = data.restrictWarehousesToAssigned;
    this._editWarehouseIds = [...(data.assignedWarehouseIds ?? [])];
  }

  private async _selectStore(storeId: string, resetTabIfChanged = true): Promise<void> {
    const requestId = ++this.#selectRequestId;
    const isDifferentStore = this._selectedStore?.id.toLowerCase() !== storeId.toLowerCase();
    this._isBusy = true;
    const { data, error } = await MerchelloApi.getStore(storeId);
    if (!this.isConnected || requestId !== this.#selectRequestId) return;
    this._isBusy = false;

    if (error || !data) {
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(this, "merchelloStatus_error", "Error"),
          message:
            error?.message ??
            localizeTerm(this, "merchelloStores_failedToLoadDetails", "Unable to load store details."),
        },
      });
      return;
    }

    if (resetTabIfChanged && isDifferentStore) {
      this._activeTab = "general";
    }

    this._selectedStore = data;
    this._hydrateDraftsFromStore(data);

    if (data.assignedProducts && data.assignedProducts.length > 0) {
      const infoMap: Record<string, { name: string; sku?: string | null; productTypeName?: string | null }> = {
        ...this._productInfoByRootId,
      };
      for (const product of data.assignedProducts) {
        if (product.productRootId && product.name) {
          infoMap[product.productRootId.toLowerCase()] = {
            name: product.name,
            sku: product.sku,
            productTypeName: product.productTypeName,
          };
        }
      }
      this._productInfoByRootId = infoMap;
    }

    if (isDifferentStore) {
      await this.updateComplete;
      this.shadowRoot?.querySelector(".store-inspector")?.scrollIntoView({
        behavior: "smooth",
        block: "nearest",
      });
    }
  }

  private _resetCreateForm(): void {
    this._createName = "";
    this._createKey = "";
    this._createKeyManuallyEdited = false;
    this._createCurrency = "USD";
    this._createCountry = "US";
    this._createMode = 0;
    this._createCloneFromId = "";
    this._createUmbracoRootKey = "";
    this._createHostname = "";
    this._createPathPrefix = "";
  }

  private _slugifyStoreKey(name: string): string {
    return name
      .trim()
      .toLowerCase()
      .replace(/[^a-z0-9]+/g, "-")
      .replace(/^-+|-+$/g, "")
      .slice(0, 64);
  }

  private _formatRoutePreview(hostname?: string | null, pathPrefix?: string | null): string {
    const cleanHost = (hostname ?? "").trim();
    const rawPrefix = (pathPrefix ?? "").trim().replace(/^\/+|\/+$/g, "");
    const prefixPart = rawPrefix ? `/${rawPrefix}` : "";
    const hasExplicitHost = cleanHost.length > 0 && cleanHost !== "*";
    if (!hasExplicitHost && !prefixPart) {
      return localizeTerm(
        this,
        "merchelloStores_routeFallbackPreview",
        "Matches by Umbraco root or default fallback",
      );
    }
    if (!hasExplicitHost) {
      return localizeTerm(this, "merchelloStores_routeAnyHostPrefix", "Any host · %0%", prefixPart);
    }
    return `${cleanHost}${prefixPart || "/"}`;
  }

  private async _handleCreateStore(): Promise<void> {
    const displayName = this._createName.trim();
    const storeKey = (this._createKey.trim() || this._slugifyStoreKey(displayName)).toLowerCase();
    if (!displayName || !storeKey) {
      this.#notificationContext?.peek("warning", {
        data: {
          headline: localizeTerm(this, "merchelloStores_validationHeadline", "Validation"),
          message: localizeTerm(
            this,
            "merchelloStores_validationNameKeyRequired",
            "Display Name and Store Key are required.",
          ),
        },
      });
      return;
    }

    this._isBusy = true;
    const { data, error } = await MerchelloApi.createStore({
      displayName,
      storeKey,
      storeCurrencyCode: this._createCurrency.trim().toUpperCase() || null,
      defaultShippingCountry: this._createCountry.trim().toUpperCase() || null,
      storeMode: this._createMode,
      cloneFromStoreId: this._createCloneFromId || null,
      umbracoRootKey: this._createUmbracoRootKey || null,
      hostname: this._createHostname.trim() || null,
      pathPrefix: this._createPathPrefix.trim() || null,
    });
    if (!this.isConnected) return;
    this._isBusy = false;

    if (error || !data) {
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(this, "merchelloStores_failedToCreate", "Failed to create store"),
          message: error?.message ?? localizeTerm(this, "merchelloStores_unknownError", "Unknown error"),
        },
      });
      return;
    }

    this.#notificationContext?.peek("positive", {
      data: {
        headline: localizeTerm(this, "merchelloStores_storeCreated", "Store created"),
        message: `${data.displayName} (${data.storeKey})`,
      },
    });
    this._showCreateForm = false;
    this._resetCreateForm();
    await refreshAccessibleStores();
    await this._loadInitial();
    await this._selectStore(data.id);
  }

  private async _handlePickCatalogProducts(): Promise<void> {
    if (!this.#modalManager || !this._selectedStore || !this._canReadCatalog) return;
    const modal = this.#modalManager.open(this, MERCHELLO_PRODUCT_PICKER_MODAL, {
      data: {
        config: {
          currencySymbol: this._selectedStore.storeCurrencySymbol || "$",
          currencyCode: this._selectedStore.storeCurrencyCode || "USD",
          selectRoots: true,
          propertyEditorMode: true,
          showAddons: false,
          ignoreStoreCatalogFilter: true,
          excludeProductIds: this._editProductRootIds,
        },
      },
    });
    try {
      const value = await modal.onSubmit();
      const selections = value?.selections ?? [];
      if (selections.length === 0) return;

      const existingLower = new Set(this._editProductRootIds.map((id) => id.toLowerCase()));
      const addedIds: string[] = [];
      const nextInfo: Record<string, { name: string; sku?: string | null; productTypeName?: string | null }> = {
        ...this._productInfoByRootId,
      };

      for (const sel of selections) {
        const rootId = sel.productRootId || sel.productId;
        if (!rootId) continue;
        const lower = rootId.toLowerCase();
        if (sel.name) {
          nextInfo[lower] = {
            name: sel.name,
            sku: sel.sku ?? nextInfo[lower]?.sku,
            productTypeName: nextInfo[lower]?.productTypeName,
          };
        }
        if (!existingLower.has(lower)) {
          existingLower.add(lower);
          addedIds.push(rootId);
        }
      }

      this._productInfoByRootId = nextInfo;
      if (addedIds.length > 0) {
        this._editProductRootIds = [...this._editProductRootIds, ...addedIds];
      }
    } catch {
      // User cancelled picker
    }
  }

  private _removeCatalogProduct(productRootId: string): void {
    const target = productRootId.toLowerCase();
    this._editProductRootIds = this._editProductRootIds.filter((id) => id.toLowerCase() !== target);
  }

  private _toggleUserGroup(groupKey: string, checked: boolean): void {
    const lower = groupKey.toLowerCase();
    if (checked) {
      if (!this._editAllowedGroupKeys.some((k) => k.toLowerCase() === lower)) {
        this._editAllowedGroupKeys = [...this._editAllowedGroupKeys, groupKey];
      }
    } else {
      this._editAllowedGroupKeys = this._editAllowedGroupKeys.filter((k) => k.toLowerCase() !== lower);
    }
  }

  private async _handleSaveMetadata(): Promise<void> {
    if (!this._selectedStore) return;
    this._isBusy = true;
    const storeId = this._selectedStore.id;
    const { data, error } = await MerchelloApi.changeStoreMetadata(storeId, this._getMetadataChanges(this._selectedStore));
    if (!this.isConnected) return;
    this._isBusy = false;

    if (error || !data) {
      if (error && this._selectedStore?.id === storeId) {
        this._selectedStore = acceptLiveSettings(this._selectedStore, error);
      }
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(this, "merchelloStores_failedToUpdate", "Failed to update store"),
          message:
            (error instanceof SettingConflictError
              ? localizeTerm(
                  this,
                  "merchelloSettings_settingsConflict",
                  "Somebody else changed these settings while you were editing: %0%. Nothing was saved. Save again to use your values instead.",
                  error.settingConflicts.map(describeConflict).join(", "),
                )
              : error?.message) ?? localizeTerm(this, "merchelloStores_unknownError", "Unknown error"),
        },
      });
      return;
    }

    this.#notificationContext?.peek("positive", {
      data: {
        headline: localizeTerm(this, "merchelloStores_storeUpdated", "Store updated"),
        message: data.displayName,
      },
    });
    await refreshAccessibleStores();
    await this._loadInitial();
  }

  private async _handleArchiveStore(store: StoreSummaryDto): Promise<void> {
    if (store.isDefault) return;
    if (this.#modalManager) {
      this._isBusy = true;
      const { data: business, error: businessError } = await MerchelloApi.getStoreOpenBusiness(store.id);
      if (!this.isConnected) return;
      this._isBusy = false;
      if (businessError || !business) {
        this.#notificationContext?.peek("danger", {
          data: {
            headline: localizeTerm(this, "merchelloStores_failedToArchive", "Failed to archive store"),
            message: businessError?.message ?? "",
          },
        });
        return;
      }

      const question = localizeTerm(
        this,
        "merchelloStores_archiveStoreConfirmContent",
        'Archive "%0%" (%1%)? Customers will no longer be routed to this store until it is reactivated.',
        store.displayName,
        store.storeKey,
      );
      const openBusiness =
        business.openOrderCount + business.activeSubscriptionCount > 0
          ? localizeTerm(
              this,
              "merchelloStores_archiveStoreOpenBusiness",
              "Open orders: %0%. Active subscriptions: %1%. They continue after archiving, with payments, renewals, deliveries and emails. Only invoice reminders stop.",
              formatNumber(business.openOrderCount),
              formatNumber(business.activeSubscriptionCount),
            )
          : "";
      const modal = this.#modalManager.open(this, UMB_CONFIRM_MODAL, {
        data: {
          headline: localizeTerm(this, "merchelloStores_archiveStoreHeadline", "Archive Store"),
          content: [question, openBusiness].filter(Boolean).join(" "),
          confirmLabel: localizeTerm(this, "merchelloStores_archive", "Archive"),
          color: "danger",
        },
      });
      try {
        await modal.onSubmit();
      } catch {
        return;
      }
    }
    this._isBusy = true;
    const { error } = await MerchelloApi.archiveStore(store.id);
    if (!this.isConnected) return;
    this._isBusy = false;

    if (error) {
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(this, "merchelloStores_failedToArchive", "Failed to archive store"),
          message: error.message,
        },
      });
      return;
    }

    this.#notificationContext?.peek("positive", {
      data: {
        headline: localizeTerm(this, "merchelloStores_storeArchived", "Store archived"),
        message: store.displayName,
      },
    });
    if (this._selectedStore?.id === store.id) {
      this._selectedStore = null;
    }
    await refreshAccessibleStores();
    await this._loadInitial();
  }

  private async _handleReactivateStore(store: StoreSummaryDto): Promise<void> {
    await this._switchOn(store, "isActive", {
      done: localizeTerm(this, "merchelloStores_storeReactivated", "Store reactivated"),
      failed: localizeTerm(this, "merchelloStores_failedToReactivate", "Failed to reactivate store"),
    });
  }

  /** Repairs a shop in which more than one store is marked as the default store. */
  private async _handleKeepOnlyDefault(store: StoreSummaryDto): Promise<void> {
    const ok = await this._confirmDiscardChangesIfDirty();
    if (!ok || !this.isConnected) return;
    await this._switchOn(store, "isDefault", {
      done: localizeTerm(this, "merchelloStores_storeUpdated", "Store updated"),
      failed: localizeTerm(this, "merchelloStores_failedToUpdate", "Failed to update store"),
    });
  }

  private async _switchOn(
    store: StoreSummaryDto,
    field: "isActive" | "isDefault",
    headlines: { done: string; failed: string },
  ): Promise<void> {
    this._isBusy = true;
    const { error } = await MerchelloApi.changeStoreMetadata(store.id, { changes: [{ field, value: true }] });
    if (!this.isConnected) return;
    this._isBusy = false;

    if (error) {
      this.#notificationContext?.peek("danger", { data: { headline: headlines.failed, message: error.message } });
      return;
    }

    this.#notificationContext?.peek("positive", { data: { headline: headlines.done, message: store.displayName } });
    await refreshAccessibleStores();
    await this._loadInitial();
  }

  private _hasAnotherDefaultStore(store: StoreSummaryDto): boolean {
    return store.isDefault && this._stores.some((other) => other.isDefault && other.id !== store.id);
  }

  private async _handleSaveDomains(): Promise<void> {
    if (!this._selectedStore) return;
    this._domainsError = null;

    const hasIncompleteRow = this._editDomains.some(
      (d) => !d.umbracoRootKey?.trim() && !d.hostname?.trim() && !d.pathPrefix?.trim(),
    );
    if (hasIncompleteRow) {
      this._domainsError = localizeTerm(
        this,
        "merchelloStores_domainRowValidationError",
        "Each domain binding must specify at least a Hostname, Path Prefix, or Umbraco Site Root. Remove any empty or culture-only rows before saving.",
      );
      return;
    }

    this._isBusy = true;
    const storeId = this._selectedStore.id;
    const { data, error } = await MerchelloApi.changeStoreDomains(storeId, {
      changes: buildDomainChanges(this._selectedStore.domains ?? [], this._editDomains),
    });
    if (!this.isConnected) return;
    this._isBusy = false;

    if (error || !data) {
      if (error instanceof SettingConflictError && this._selectedStore?.id === storeId) {
        this._showLiveDomains(this._selectedStore, error);
      }
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(this, "merchelloStores_failedToSaveDomains", "Failed to save domains"),
          message: error?.message ?? localizeTerm(this, "merchelloStores_unknownError", "Unknown error"),
        },
      });
      return;
    }

    const updatedMessage =
      data.length === 1
        ? localizeTerm(this, "merchelloStores_bindingsUpdatedSingular", "%0% binding updated.", data.length)
        : localizeTerm(this, "merchelloStores_bindingsUpdatedPlural", "%0% bindings updated.", data.length);
    this.#notificationContext?.peek("positive", {
      data: {
        headline: localizeTerm(this, "merchelloStores_domainsSaved", "Domains saved"),
        message: updatedMessage,
      },
    });
    await this._loadInitial();
  }

  /** Shows what a colleague saved, with the user's own edits on top, so the next save starts from there. */
  private _showLiveDomains(store: StoreDetailDto, error: SettingConflictError): void {
    const live = error.settingConflicts.find((conflict) => conflict.field === "domains")?.currentValue;
    if (!Array.isArray(live)) return;
    const liveDomains = live as StoreDomainDto[];
    this._editDomains = mergeDomainEdits(store.domains ?? [], this._editDomains, liveDomains);
    this._selectedStore = { ...store, domains: liveDomains };
  }

  private async _handleSaveCatalogAndWarehouses(): Promise<void> {
    const store = this._selectedStore;
    if (!store) return;
    const products = getIdChanges(store.assignedProductRootIds, this._editProductRootIds);
    const warehouses = getIdChanges(store.assignedWarehouseIds, this._editWarehouseIds);
    const isCatalogRestrictionChanged = this._editRestrictCatalog !== store.restrictCatalogToAssignedProducts;
    const isWarehouseRestrictionChanged = this._editRestrictWarehouses !== store.restrictWarehousesToAssigned;
    this._isBusy = true;

    // Run catalog and warehouse updates sequentially so SQLite never hits a concurrent write lock
    // updating the same merchelloStores row in parallel.
    const catalogRes =
      isCatalogRestrictionChanged || hasIdChanges(products)
        ? await MerchelloApi.changeStoreCatalog(store.id, {
            ...(isCatalogRestrictionChanged ? { restrictCatalogToAssignedProducts: this._editRestrictCatalog } : {}),
            addProductRootIds: products.added,
            removeProductRootIds: products.removed,
          })
        : {};

    if (!this.isConnected) return;
    if (catalogRes.error) {
      this._isBusy = false;
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(
            this,
            "merchelloStores_failedToSaveCatalog",
            "Failed to save catalogue scoping",
          ),
          message: catalogRes.error.message,
        },
      });
      return;
    }

    const warehouseRes =
      isWarehouseRestrictionChanged || hasIdChanges(warehouses)
        ? await MerchelloApi.changeStoreWarehouses(store.id, {
            ...(isWarehouseRestrictionChanged ? { restrictWarehousesToAssigned: this._editRestrictWarehouses } : {}),
            addWarehouseIds: warehouses.added,
            removeWarehouseIds: warehouses.removed,
          })
        : {};

    if (!this.isConnected) return;
    this._isBusy = false;

    if (warehouseRes.error) {
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(
            this,
            "merchelloStores_failedToSaveWarehouses",
            "Failed to save warehouse scoping",
          ),
          message: warehouseRes.error.message,
        },
      });
      return;
    }

    this.#notificationContext?.peek("positive", {
      data: {
        headline: localizeTerm(
          this,
          "merchelloStores_catalogWarehousesUpdated",
          "Catalogue & Warehouses updated",
        ),
        message: store.displayName,
      },
    });
    await this._loadInitial();
  }

  private async _handleRevertProviderOverride(providerType: string, providerKey: string): Promise<void> {
    if (!this._selectedStore) return;
    if (this.#modalManager) {
      const modal = this.#modalManager.open(this, UMB_CONFIRM_MODAL, {
        data: {
          headline: localizeTerm(
            this,
            "merchelloStores_revertOverrideHeadline",
            "Revert Provider Override",
          ),
          content: localizeTerm(
            this,
            "merchelloStores_revertOverrideContent",
            'Revert "%0%" (%1%) for "%2%" back to inherited Global configuration? Store-specific credentials and settings for this provider will be deleted.',
            providerKey,
            providerType,
            this._selectedStore.displayName,
          ),
          confirmLabel: localizeTerm(this, "merchelloStores_revertToGlobal", "Revert to Global"),
          color: "danger",
        },
      });
      try {
        await modal.onSubmit();
      } catch {
        return;
      }
    }
    this._isBusy = true;
    const { error } = await MerchelloApi.revertProviderOverride(
      this._selectedStore.id,
      providerType,
      providerKey,
    );
    if (!this.isConnected) return;
    this._isBusy = false;

    if (error) {
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(this, "merchelloStores_revertFailed", "Revert failed"),
          message: error.message,
        },
      });
      return;
    }

    this.#notificationContext?.peek("positive", {
      data: {
        headline: localizeTerm(this, "merchelloStores_revertedToGlobal", "Reverted to Global"),
        message: localizeTerm(
          this,
          "merchelloStores_nowInheritsGlobal",
          "%0% now inherits Global config.",
          providerKey,
        ),
      },
    });
    await this._selectStore(this._selectedStore.id, false);
  }

  private async _handleCopyWebhookUrl(path: string): Promise<void> {
    const fullUrl =
      typeof window !== "undefined" ? `${window.location.origin}${path}` : path;
    try {
      await navigator.clipboard.writeText(fullUrl);
      this.#notificationContext?.peek("positive", {
        data: {
          headline: localizeTerm(this, "merchelloStores_copiedWebhookUrl", "Copied webhook URL"),
          message: fullUrl,
        },
      });
    } catch {
      this.#notificationContext?.peek("warning", {
        data: {
          headline: localizeTerm(this, "merchelloStores_webhookUrl", "Webhook URL"),
          message: fullUrl,
        },
      });
    }
  }

  private async _handleSwitchToStore(store: StoreSummaryDto): Promise<void> {
    await setActiveStore(store.id);
    this.#notificationContext?.peek("positive", {
      data: {
        headline: localizeTerm(this, "merchelloStores_activeStoreSwitched", "Active store switched"),
        message: `${store.displayName} (${store.storeCurrencyCode})`,
      },
    });
  }

  private async _handleOpenStoreSettings(store: StoreSummaryDto, tab?: string): Promise<void> {
    if (this._stores.filter((s) => s.isActive).length > 1) {
      await setActiveStore(store.id);
    }
    navigateToStoreSettings(tab);
  }

  private async _handleOpenStoreProviders(store: StoreSummaryDto): Promise<void> {
    if (this._stores.filter((s) => s.isActive).length > 1) {
      await setActiveStore(store.id);
    }
    navigateToProviders();
  }

  private _renderRoutingCell(store: StoreSummaryDto) {
    const summaries = store.domainSummaries ?? [];
    if (summaries.length === 0) {
      if (store.domainCount > 0) {
        const bindingText =
          store.domainCount === 1
            ? localizeTerm(this, "merchelloStores_bindingCountSingular", "%0% binding", store.domainCount)
            : localizeTerm(this, "merchelloStores_bindingCountPlural", "%0% bindings", store.domainCount);
        return html`<span class="muted">${bindingText}</span>`;
      }
      return html`
        <span class="routing-fallback">
          ${store.isDefault
            ? localizeTerm(this, "merchelloStores_defaultRoute", "Default (/)")
            : localizeTerm(this, "merchelloStores_noRouteBound", "No route bound")}
        </span>
      `;
    }

    const visible = summaries.slice(0, 2);
    const extraCount = summaries.length - visible.length;
    return html`
      <div class="routing-chips">
        ${visible.map((route) => html`<code class="route-chip">${route}</code>`)}
        ${extraCount > 0 ? html`<span class="muted">+${extraCount}</span>` : nothing}
      </div>
    `;
  }

  override render() {
    const activeCount = this._stores.filter((s) => s.isActive).length;
    const isMultiStore = activeCount > 1;
    const activeSidebarStoreId = this._activeSidebarStoreId;
    const createStoreLabel = localizeTerm(this, "merchelloStores_createStore", "Create Store");
    const cancelLabel = localizeTerm(this, "merchelloCommon_cancel", "Cancel");
    const defaultLabel = localizeTerm(this, "merchelloCommon_default", "Default");
    const activeLabel = localizeTerm(this, "merchelloCommon_active", "Active");
    const archivedLabel = localizeTerm(this, "merchelloStatus_archived", "Archived");
    const manageLabel = localizeTerm(this, "merchelloCommon_manage", "Manage");
    const settingsLabel = localizeTerm(this, "merchelloStores_settings", "Settings");
    const switchLabel = localizeTerm(this, "merchelloStores_switch", "Switch");
    const archiveLabel = localizeTerm(this, "merchelloStores_archive", "Archive");
    const reactivateLabel = localizeTerm(this, "merchelloStores_reactivate", "Reactivate");

    return html`
      <div class="stores-layout">
        ${this._showCreateForm ? this._renderCreateForm() : nothing}

        <uui-box headline=${localizeTerm(this, "merchelloStores_storefrontsCount", "Storefronts (%0%)", activeCount)}>
          <div slot="header-actions" class="header-actions">
            ${this._isAdmin
              ? html`
                  <uui-button
                    look=${this._showCreateForm ? "secondary" : "primary"}
                    color=${this._showCreateForm ? "default" : "positive"}
                    label=${this._showCreateForm
                      ? localizeTerm(this, "merchelloStores_closeCreateForm", "Close create store form")
                      : createStoreLabel}
                    @click=${() => {
                      this._showCreateForm = !this._showCreateForm;
                      this._resetCreateForm();
                    }}
                  >
                    ${this._showCreateForm ? cancelLabel : createStoreLabel}
                  </uui-button>
                `
              : nothing}
          </div>

          <p class="intro">
            ${localizeTerm(
              this,
              "merchelloStores_listIntro",
              "Define each storefront's routing, catalogue & warehouse scope, staff access, and provider overrides here. Use Settings on any store (or Store Settings in the sidebar) to configure that store's branding, currency, policies, checkout customisation, and emails.",
            )}
          </p>

          ${this._isLoading
            ? html`<div class="loading-row"><uui-loader-circle></uui-loader-circle> ${localizeTerm(this, "merchelloStores_loadingStores", "Loading stores...")}</div>`
            : this._loadError
              ? html`
                  <div class="error-banner" role="alert">
                    <uui-icon name="icon-alert"></uui-icon>
                    <span>${this._loadError}</span>
                    <uui-button
                      look="secondary"
                      compact
                      label=${localizeTerm(this, "merchelloCommon_retry", "Retry")}
                      @click=${() => void this._loadInitial()}
                    >
                      ${localizeTerm(this, "merchelloCommon_retry", "Retry")}
                    </uui-button>
                  </div>
                `
              : html`
                  <div class="table-container">
                    <uui-table>
                      <uui-table-head>
                        <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_store", "Store")}</uui-table-head-cell>
                        <uui-table-head-cell>${localizeTerm(this, "merchelloStores_colRouting", "Routing")}</uui-table-head-cell>
                        <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_currency", "Currency")}</uui-table-head-cell>
                        <uui-table-head-cell>${localizeTerm(this, "merchelloStores_colMode", "Mode")}</uui-table-head-cell>
                        <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_status", "Status")}</uui-table-head-cell>
                        <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_actions", "Actions")}</uui-table-head-cell>
                      </uui-table-head>
                      ${this._stores.map((store) => {
                        const isSelected = this._selectedStore?.id === store.id;
                        const isSidebarCurrent = isMultiStore && activeSidebarStoreId === store.id.toLowerCase();
                        return html`
                          <uui-table-row class=${isSelected ? "selected-row" : ""}>
                            <uui-table-cell>
                              <div class="store-cell">
                                <div class="store-title-line">
                                  <strong>${store.displayName}</strong>
                                  ${store.isDefault
                                    ? html`<uui-tag color="positive" look="primary">${defaultLabel}</uui-tag>`
                                    : nothing}
                                </div>
                                <div class="store-sub-line">
                                  <code class="sub-code">${store.storeKey}</code>
                                  ${isSidebarCurrent
                                    ? html`<uui-tag color="default" look="secondary">${activeLabel}</uui-tag>`
                                    : nothing}
                                </div>
                              </div>
                            </uui-table-cell>
                            <uui-table-cell>${this._renderRoutingCell(store)}</uui-table-cell>
                            <uui-table-cell class="tabular-cell">
                              ${store.storeCurrencyCode} (${store.storeCurrencySymbol})
                            </uui-table-cell>
                            <uui-table-cell>
                              <uui-tag look="secondary">${formatStoreModeLabel(store.storeMode)}</uui-tag>
                            </uui-table-cell>
                            <uui-table-cell>
                              <uui-tag color=${store.isActive ? "positive" : "default"} look="secondary">
                                ${store.isActive ? activeLabel : archivedLabel}
                              </uui-tag>
                            </uui-table-cell>
                            <uui-table-cell>
                              <div class="row-actions">
                                <uui-button
                                  compact
                                  look=${isSelected ? "primary" : "secondary"}
                                  label=${localizeTerm(this, "merchelloStores_manageNamedStore", "Manage %0%", store.displayName)}
                                  @click=${() => void this._handleRequestSelectStore(store.id)}
                                >
                                  ${manageLabel}
                                </uui-button>
                                ${store.isActive
                                  ? html`
                                      <uui-button
                                        compact
                                        look="outline"
                                        label=${localizeTerm(this, "merchelloStores_configureSettingsForStore", "Configure settings for %0%", store.displayName)}
                                        @click=${() => void this._handleOpenStoreSettings(store)}
                                      >
                                        ${settingsLabel}
                                      </uui-button>
                                    `
                                  : nothing}
                                ${store.isActive && isMultiStore && !isSidebarCurrent
                                  ? html`
                                      <uui-button
                                        compact
                                        look="outline"
                                        label=${localizeTerm(this, "merchelloStores_switchSidebarStoreLabel", "Switch active sidebar store to %0%", store.displayName)}
                                        @click=${() => void this._handleSwitchToStore(store)}
                                      >
                                        ${switchLabel}
                                      </uui-button>
                                    `
                                  : nothing}
                                ${this._isAdmin && !store.isDefault && store.isActive
                                  ? html`
                                      <uui-button
                                        compact
                                        look="outline"
                                        color="danger"
                                        label=${localizeTerm(this, "merchelloStores_archiveNamedStore", "Archive %0%", store.displayName)}
                                        ?disabled=${this._isBusy}
                                        @click=${() => void this._handleArchiveStore(store)}
                                      >
                                        ${archiveLabel}
                                      </uui-button>
                                    `
                                  : nothing}
                                ${this._isAdmin && !store.isActive
                                  ? html`
                                      <uui-button
                                        compact
                                        look="outline"
                                        color="positive"
                                        label=${localizeTerm(this, "merchelloStores_reactivateNamedStore", "Reactivate %0%", store.displayName)}
                                        ?disabled=${this._isBusy}
                                        @click=${() => void this._handleReactivateStore(store)}
                                      >
                                        ${reactivateLabel}
                                      </uui-button>
                                    `
                                  : nothing}
                              </div>
                            </uui-table-cell>
                          </uui-table-row>
                        `;
                      })}
                    </uui-table>
                  </div>
                `}
        </uui-box>

        ${this._selectedStore ? this._renderSelectedStoreDetail(this._selectedStore) : nothing}
      </div>
    `;
  }

  private _renderCreateForm() {
    const currencyOptions =
      this._currencies.length > 0
        ? this._currencies.map((c) => ({
            name: `${c.code} (${c.symbol}) — ${c.name}`,
            value: c.code,
            selected: c.code.toUpperCase() === this._createCurrency.toUpperCase(),
          }))
        : [
            { name: "USD ($) — US Dollar", value: "USD", selected: this._createCurrency === "USD" },
            { name: "GBP (£) — British Pound", value: "GBP", selected: this._createCurrency === "GBP" },
            { name: "EUR (€) — Euro", value: "EUR", selected: this._createCurrency === "EUR" },
          ];

    const countryOptions =
      this._countries.length > 0
        ? this._countries.map((c) => ({
            name: `${c.name} (${c.code})`,
            value: c.code,
            selected: c.code.toUpperCase() === this._createCountry.toUpperCase(),
          }))
        : [{ name: "United States (US)", value: "US", selected: true }];

    const modeOptions = [
      {
        name: localizeTerm(
          this,
          "merchelloStores_modeSimpleOption",
          "Simple (Single shipping location)",
        ),
        value: "0",
        selected: this._createMode === 0,
      },
      {
        name: localizeTerm(
          this,
          "merchelloStores_modeEnterpriseOption",
          "Enterprise (Multi-warehouse & 3PL)",
        ),
        value: "1",
        selected: this._createMode === 1,
      },
    ];

    const cloneOptions = [
      {
        name: localizeTerm(this, "merchelloStores_cloneStartFresh", "Start fresh (recommended)"),
        value: "",
        selected: !this._createCloneFromId,
      },
      ...this._stores.map((store) => ({
        name: `${store.displayName} (${store.storeKey})`,
        value: store.id,
        selected: this._createCloneFromId === store.id,
      })),
    ];

    const rootOptions = [
      {
        name: localizeTerm(
          this,
          "merchelloStores_rootOptionNonePrefix",
          "None (match by host / path prefix)",
        ),
        value: "",
        selected: !this._createUmbracoRootKey,
      },
      ...this._umbracoRoots.map((root) => ({
        name: `${root.name}${root.url ? ` (${root.url})` : ""}`,
        value: root.key,
        selected: this._createUmbracoRootKey.toLowerCase() === root.key.toLowerCase(),
      })),
    ];

    const cancelLabel = localizeTerm(this, "merchelloCommon_cancel", "Cancel");
    const displayNameLabel = localizeTerm(this, "merchelloStores_displayName", "Display Name");
    const storeCurrencyLabel = localizeTerm(this, "merchelloStores_storeCurrency", "Store Currency");
    const defaultShippingCountryLabel = localizeTerm(
      this,
      "merchelloStores_defaultShippingCountry",
      "Default Shipping Country",
    );
    const storeModeLabel = localizeTerm(this, "merchelloStores_storeMode", "Store Mode");
    const cloneSettingsFromLabel = localizeTerm(
      this,
      "merchelloStores_cloneSettingsFrom",
      "Clone Settings From",
    );
    const umbracoSiteRootLabel = localizeTerm(
      this,
      "merchelloStores_umbracoSiteRoot",
      "Umbraco Site Root",
    );

    return html`
      <uui-box headline=${localizeTerm(this, "merchelloStores_createNewStoreHeadline", "Create New Store")} class="create-store-box">
        <div slot="header-actions">
          <uui-button
            look="secondary"
            compact
            label=${localizeTerm(this, "merchelloStores_closeCreateForm", "Close create store form")}
            @click=${() => {
              this._showCreateForm = false;
              this._resetCreateForm();
            }}
          >
            ${cancelLabel}
          </uui-button>
        </div>

        <p class="intro">
          ${localizeTerm(
            this,
            "merchelloStores_createStoreIntro",
            "Create an isolated storefront with its own currency, checkout branding, domains, policies, emails, and optional catalogue/warehouse scope.",
          )}
        </p>

        <div class="create-sections">
          <div class="create-section">
            <h4 class="section-heading">${localizeTerm(this, "merchelloStores_identityAndDefaults", "Identity & Defaults")}</h4>
            <div class="form-grid">
              <div class="field">
                <label for="create-store-name">${displayNameLabel} *</label>
                <uui-input
                  id="create-store-name"
                  label=${displayNameLabel}
                  placeholder=${localizeTerm(this, "merchelloStores_displayNamePlaceholder", "UK Flagship")}
                  .value=${this._createName}
                  @input=${(e: Event) => {
                    const value = (e.target as HTMLInputElement).value;
                    this._createName = value;
                    if (!this._createKeyManuallyEdited) {
                      this._createKey = this._slugifyStoreKey(value);
                    }
                  }}
                ></uui-input>
              </div>
              <div class="field">
                <label for="create-store-key">${localizeTerm(this, "merchelloStores_storeKeySlugLabel", "Store Key (URL & webhook slug) *")}</label>
                <uui-input
                  id="create-store-key"
                  label=${localizeTerm(this, "merchelloStores_storeKey", "Store Key")}
                  placeholder="uk"
                  .value=${this._createKey}
                  @input=${(e: Event) => {
                    const value = (e.target as HTMLInputElement).value;
                    this._createKey = value;
                    this._createKeyManuallyEdited = value.trim().length > 0;
                  }}
                ></uui-input>
              </div>
              <div class="field">
                <label for="create-store-currency">${storeCurrencyLabel}</label>
                <uui-select
                  id="create-store-currency"
                  label=${storeCurrencyLabel}
                  .options=${currencyOptions}
                  @change=${(e: Event) => {
                    this._createCurrency = (e.target as HTMLSelectElement).value || "USD";
                  }}
                ></uui-select>
              </div>
              <div class="field">
                <label for="create-store-country">${defaultShippingCountryLabel}</label>
                <uui-select
                  id="create-store-country"
                  label=${defaultShippingCountryLabel}
                  .options=${countryOptions}
                  @change=${(e: Event) => {
                    this._createCountry = (e.target as HTMLSelectElement).value || "US";
                  }}
                ></uui-select>
              </div>
              <div class="field">
                <label for="create-store-mode">${storeModeLabel}</label>
                <uui-select
                  id="create-store-mode"
                  label=${storeModeLabel}
                  .options=${modeOptions}
                  @change=${(e: Event) => {
                    this._createMode = Number((e.target as HTMLSelectElement).value) === 1 ? 1 : 0;
                  }}
                ></uui-select>
              </div>
              <div class="field">
                <label for="create-store-clone">${cloneSettingsFromLabel}</label>
                <uui-select
                  id="create-store-clone"
                  label=${cloneSettingsFromLabel}
                  .options=${cloneOptions}
                  @change=${(e: Event) => {
                    this._createCloneFromId = (e.target as HTMLSelectElement).value;
                  }}
                ></uui-select>
                <span class="field-hint">${localizeTerm(this, "merchelloStores_cloneSettingsHint", "Excludes orders, customers, and provider secrets.")}</span>
              </div>
            </div>
          </div>

          <div class="create-section">
            <h4 class="section-heading">${localizeTerm(this, "merchelloStores_initialRoutingHeading", "Initial Storefront Routing (Optional)")}</h4>
            <div class="form-grid">
              <div class="field">
                <label for="create-store-hostname">${localizeTerm(this, "merchelloStores_hostname", "Hostname")}</label>
                <uui-input
                  id="create-store-hostname"
                  label=${localizeTerm(this, "merchelloStores_initialHostname", "Initial Hostname")}
                  placeholder=${localizeTerm(this, "merchelloStores_hostnamePlaceholderCreate", "Leave blank for any host (or shop.example.co.uk)")}
                  .value=${this._createHostname}
                  @input=${(e: Event) => {
                    this._createHostname = (e.target as HTMLInputElement).value;
                  }}
                ></uui-input>
              </div>
              <div class="field">
                <label for="create-store-path-prefix">${localizeTerm(this, "merchelloStores_pathPrefix", "Path Prefix")}</label>
                <uui-input
                  id="create-store-path-prefix"
                  label=${localizeTerm(this, "merchelloStores_initialPathPrefix", "Initial Path Prefix")}
                  placeholder="/uk"
                  .value=${this._createPathPrefix}
                  @input=${(e: Event) => {
                    this._createPathPrefix = (e.target as HTMLInputElement).value;
                  }}
                ></uui-input>
              </div>
              <div class="field">
                <label for="create-store-root">${umbracoSiteRootLabel}</label>
                <uui-select
                  id="create-store-root"
                  label=${umbracoSiteRootLabel}
                  .options=${rootOptions}
                  @change=${(e: Event) => {
                    this._createUmbracoRootKey = (e.target as HTMLSelectElement).value;
                  }}
                ></uui-select>
              </div>
            </div>
            <div class="route-preview-line">
              <uui-icon name="icon-link"></uui-icon>
              <span>${localizeTerm(this, "merchelloStores_routePreview", "Route preview:")} <code>${this._formatRoutePreview(this._createHostname, this._createPathPrefix)}</code></span>
            </div>
          </div>
        </div>

        <div class="form-actions form-actions-end">
          <uui-button
            look="secondary"
            label=${localizeTerm(this, "merchelloStores_cancelCreatingStore", "Cancel creating store")}
            @click=${() => {
              this._showCreateForm = false;
              this._resetCreateForm();
            }}
          >
            ${cancelLabel}
          </uui-button>
          <uui-button
            look="primary"
            color="positive"
            label=${localizeTerm(this, "merchelloStores_saveNewStore", "Save new store")}
            .state=${this._isBusy ? "waiting" : undefined}
            ?disabled=${this._isBusy}
            @click=${() => void this._handleCreateStore()}
          >
            ${localizeTerm(this, "merchelloStores_createStore", "Create Store")}
          </uui-button>
        </div>
      </uui-box>
    `;
  }

  private _renderSelectedStoreDetail(store: StoreDetailDto) {
    const overrideCount = store.providerOverrides.filter((p) => p.hasStoreOverride && !p.isStoreOverrideUnused).length;
    const generalTabLabel = localizeTerm(this, "merchelloStores_tabGeneralAccess", "General & Access");
    const domainsTabLabel = localizeTerm(this, "merchelloStores_tabDomainsRouting", "Domains & Routing");
    const catalogTabLabel = localizeTerm(
      this,
      "merchelloStores_tabCatalogWarehouses",
      "Catalogue & Warehouses",
    );
    const providersTabLabel = localizeTerm(
      this,
      "merchelloStores_tabProviderOverrides",
      "Provider Overrides",
    );

    return html`
      <uui-box class="store-inspector">
        <div slot="headline" class="inspector-headline">
          <uui-icon name="icon-globe-alt"></uui-icon>
          <span>${store.displayName}</span>
          <code class="headline-key">${store.storeKey}</code>
          <uui-tag look="secondary">${store.storeCurrencyCode} (${store.storeCurrencySymbol})</uui-tag>
          ${store.isDefault
            ? html`<uui-tag color="positive" look="primary">${localizeTerm(this, "merchelloCommon_default", "Default")}</uui-tag>`
            : nothing}
        </div>

        <div slot="header-actions" class="header-actions">
          ${store.isActive
            ? html`
                <uui-button
                  compact
                  look="secondary"
                  label=${localizeTerm(this, "merchelloStores_openStoreSettingsFor", "Open Store Settings for %0%", store.displayName)}
                  @click=${() => void this._handleOpenStoreSettings(store)}
                >
                  <uui-icon name="icon-settings"></uui-icon>
                  ${localizeTerm(this, "merchello_storeSettings", "Store Settings")}
                </uui-button>
                <uui-button
                  compact
                  look="secondary"
                  label=${localizeTerm(this, "merchelloStores_customiseCheckoutFor", "Customise Checkout for %0%", store.displayName)}
                  @click=${() => void this._handleOpenStoreSettings(store, "checkout")}
                >
                  <uui-icon name="icon-brush"></uui-icon>
                  ${localizeTerm(this, "merchelloStores_customiseCheckout", "Customise Checkout")}
                </uui-button>
              `
            : nothing}
          <uui-button
            compact
            look="outline"
            label=${localizeTerm(this, "merchelloStores_closeStorePanel", "Close store panel")}
            @click=${() => void this._handleCloseInspector()}
          >
            ${localizeTerm(this, "merchelloCommon_close", "Close")}
          </uui-button>
        </div>

        <uui-tab-group class="inspector-tabs">
          <uui-tab
            label=${generalTabLabel}
            ?active=${this._activeTab === "general"}
            @click=${() => void this._handleRequestTabChange("general")}
          >
            ${generalTabLabel}
          </uui-tab>
          <uui-tab
            label=${domainsTabLabel}
            ?active=${this._activeTab === "domains"}
            @click=${() => void this._handleRequestTabChange("domains")}
          >
            ${domainsTabLabel} (${this._editDomains.length})
          </uui-tab>
          <uui-tab
            label=${catalogTabLabel}
            ?active=${this._activeTab === "catalog"}
            @click=${() => void this._handleRequestTabChange("catalog")}
          >
            ${catalogTabLabel}
          </uui-tab>
          <uui-tab
            label=${providersTabLabel}
            ?active=${this._activeTab === "providers"}
            @click=${() => void this._handleRequestTabChange("providers")}
          >
            ${providersTabLabel} (${overrideCount}/${store.providerOverrides.length})
          </uui-tab>
        </uui-tab-group>

        <div class="inspector-body">
          ${this._activeTab === "general" ? this._renderGeneralTab(store) : nothing}
          ${this._activeTab === "domains" ? this._renderDomainsTab(store) : nothing}
          ${this._activeTab === "catalog" ? this._renderCatalogTab() : nothing}
          ${this._activeTab === "providers" ? this._renderProvidersTab(store) : nothing}
        </div>
      </uui-box>
    `;
  }

  private _renderGeneralTab(store: StoreDetailDto) {
    const modeOptions = [
      {
        name: localizeTerm(
          this,
          "merchelloStores_modeSimpleOption",
          "Simple (Single shipping location)",
        ),
        value: "0",
        selected: this._editStoreMode === 0,
      },
      {
        name: localizeTerm(
          this,
          "merchelloStores_modeEnterpriseOption",
          "Enterprise (Multi-warehouse & 3PL)",
        ),
        value: "1",
        selected: this._editStoreMode === 1,
      },
    ];
    const displayNameLabel = localizeTerm(this, "merchelloStores_displayName", "Display Name");
    const storeModeLabel = localizeTerm(this, "merchelloStores_storeMode", "Store Mode");
    const sortOrderLabel = localizeTerm(this, "merchelloCommon_sortOrder", "Sort order");

    return html`
      <div class="tab-content">
        <umb-property-layout
          label=${displayNameLabel}
          description=${localizeTerm(
            this,
            "merchelloStores_displayNameDescription",
            "Friendly label shown in the Backoffice Store Switcher, Orders list, and store selector.",
          )}
        >
          <div slot="editor">
            <uui-input
              label=${displayNameLabel}
              class="full-input"
              .value=${this._editDisplayName}
              ?disabled=${!this._canWriteSettings}
              @input=${(e: Event) => {
                this._editDisplayName = (e.target as HTMLInputElement).value;
              }}
            ></uui-input>
          </div>
        </umb-property-layout>

        <umb-property-layout
          label=${storeModeLabel}
          description=${localizeTerm(
            this,
            "merchelloStores_storeModeDescription",
            "Controls whether this store uses simplified single-location Shipping or Enterprise multi-warehouse & 3PL tools.",
          )}
        >
          <div slot="editor">
            ${this._canWriteSettings
              ? html`
                  <uui-select
                    label=${storeModeLabel}
                    class="full-input"
                    .options=${modeOptions}
                    @change=${(e: Event) => {
                      this._editStoreMode = Number((e.target as HTMLSelectElement).value) === 1 ? 1 : 0;
                    }}
                  ></uui-select>
                `
              : html`<uui-tag look="secondary">${formatStoreModeLabel(this._editStoreMode)}</uui-tag>`}
          </div>
        </umb-property-layout>

        <umb-property-layout
          label=${sortOrderLabel}
          description=${localizeTerm(
            this,
            "merchelloStores_sortOrderDescription",
            "Display order in the Store Switcher and Stores list.",
          )}
        >
          <div slot="editor">
            <uui-input
              type="number"
              label=${sortOrderLabel}
              .value=${String(this._editSortOrder)}
              ?disabled=${!this._canWriteSettings}
              @input=${(e: Event) => {
                this._editSortOrder = Number((e.target as HTMLInputElement).value) || 0;
              }}
            ></uui-input>
          </div>
        </umb-property-layout>

        <umb-property-layout
          label=${localizeTerm(this, "merchelloStores_statusAndDefaultLabel", "Status & Default Store")}
          description=${store.isDefault
            ? localizeTerm(
                this,
                "merchelloStores_defaultStoreLockedDescription",
                "The default store is always active and serves as the fallback storefront.",
              )
            : localizeTerm(
                this,
                "merchelloStores_statusAndDefaultDescription",
                "Toggle storefront availability or promote this store to be the default fallback store. Orders, carts and customer records stay with the store they belong to. The default store uses the global provider settings, such as the payment account, and not its own.",
              )}
        >
          <div slot="editor" class="toggle-stack">
            ${this._hasAnotherDefaultStore(store)
              ? html`
                  <div class="error-banner" role="alert">
                    <uui-icon name="icon-alert"></uui-icon>
                    <span>
                      ${localizeTerm(
                        this,
                        "merchelloStores_severalDefaultStores",
                        "Another store is marked as the default store too. Visitors on an address that belongs to no store may get the wrong one.",
                      )}
                    </span>
                    ${this._isAdmin
                      ? html`
                          <uui-button
                            look="secondary"
                            ?disabled=${this._isBusy}
                            label=${localizeTerm(this, "merchelloStores_keepOnlyDefault", "Make this the only default store")}
                            @click=${() => void this._handleKeepOnlyDefault(store)}
                          ></uui-button>
                        `
                      : nothing}
                  </div>
                `
              : nothing}
            <uui-toggle
              label=${localizeTerm(this, "merchelloStores_activeStorefrontToggle", "Active storefront")}
              .checked=${this._editIsActive}
              ?disabled=${!this._isAdmin || store.isDefault}
              @change=${(e: Event) => {
                this._editIsActive = (e.target as HTMLInputElement).checked;
              }}
            ></uui-toggle>
            <uui-toggle
              label=${localizeTerm(this, "merchelloStores_defaultStoreToggle", "Default store")}
              .checked=${this._editIsDefault}
              ?disabled=${!this._isAdmin || store.isDefault}
              @change=${(e: Event) => {
                this._editIsDefault = (e.target as HTMLInputElement).checked;
              }}
            ></uui-toggle>
          </div>
        </umb-property-layout>

        <umb-property-layout
          label=${localizeTerm(this, "merchelloStores_allowedUserGroupsLabel", "Allowed User Groups")}
          description=${localizeTerm(
            this,
            "merchelloStores_allowedUserGroupsDescription",
            "Restrict Backoffice access to specific Umbraco user groups. Leave all unchecked to allow all Merchello staff; Administrators always have access.",
          )}
        >
          <div slot="editor">
            ${this._userGroups.length > 0
              ? html`
                  <div class="check-card-grid">
                    ${this._userGroups.map((group) => {
                      const checked = this._editAllowedGroupKeys.some(
                        (k) => k.toLowerCase() === group.key.toLowerCase(),
                      );
                      return html`
                        <div class="check-card ${checked ? "is-checked" : ""}">
                          <uui-checkbox
                            label=${group.name}
                            .checked=${checked}
                            ?disabled=${!this._isAdmin}
                            @change=${(e: Event) =>
                              this._toggleUserGroup(group.key, (e.target as HTMLInputElement).checked)}
                          ></uui-checkbox>
                          <code class="inline-code">${group.alias}</code>
                        </div>
                      `;
                    })}
                  </div>
                `
              : html`<p class="hint">${localizeTerm(this, "merchelloStores_noUserGroups", "No Umbraco user groups available.")}</p>`}
          </div>
        </umb-property-layout>

        ${this._canWriteSettings
          ? html`
              <div class="form-actions form-actions-end">
                <uui-button
                  look="primary"
                  color="positive"
                  label=${localizeTerm(this, "merchelloStores_saveMetadataLabel", "Save store metadata")}
                  .state=${this._isBusy ? "waiting" : undefined}
                  ?disabled=${this._isBusy}
                  @click=${() => void this._handleSaveMetadata()}
                >
                  ${localizeTerm(this, "merchelloStores_saveGeneralSettings", "Save General Settings")}
                </uui-button>
              </div>
            `
          : nothing}
      </div>
    `;
  }

  private _renderDomainsTab(store: StoreDetailDto) {
    const primaryLabel = localizeTerm(this, "merchelloStores_primary", "Primary");
    const removeLabel = localizeTerm(this, "merchelloCommon_remove", "Remove");
    const hostnameLabel = localizeTerm(this, "merchelloStores_hostname", "Hostname");
    const pathPrefixLabel = localizeTerm(this, "merchelloStores_pathPrefix", "Path Prefix");
    const cultureLabel = localizeTerm(this, "merchelloCommon_culture", "Culture");
    const umbracoSiteRootLabel = localizeTerm(
      this,
      "merchelloStores_umbracoSiteRoot",
      "Umbraco Site Root",
    );
    const noneLabel = localizeTerm(this, "merchelloCommon_none", "None");
    const addDomainBindingLabel = localizeTerm(
      this,
      "merchelloStores_addDomainBinding",
      "Add Domain Binding",
    );
    const saveDomainsLabel = localizeTerm(this, "merchelloStores_saveDomains", "Save Domains");

    return html`
      <div class="tab-content">
        <p class="hint">
          ${localizeTerm(
            this,
            "merchelloStores_domainsIntro",
            "Bind Umbraco site roots, hostnames, and/or path prefixes (for example shop.example.com + /uk, or leave Hostname blank with Path Prefix /uk to match any environment or localhost) to route storefront and checkout requests automatically to %0%.",
            store.displayName,
          )}
        </p>

        ${this._domainsError
          ? html`
              <div class="error-banner" role="alert">
                <uui-icon name="icon-alert"></uui-icon>
                <span>${this._domainsError}</span>
              </div>
            `
          : nothing}

        ${this._editDomains.length === 0
          ? html`
              <div class="empty-callout">
                <uui-icon name="icon-globe-alt"></uui-icon>
                <div>
                  <strong>${localizeTerm(this, "merchelloStores_noDomainsHeading", "No explicit domain bindings configured")}</strong>
                  <p>
                    ${store.isDefault
                      ? localizeTerm(
                          this,
                          "merchelloStores_noDomainsDefaultHint",
                          "Because this is the Default Store, it automatically handles all storefront requests that don't match another store's binding.",
                        )
                      : localizeTerm(
                          this,
                          "merchelloStores_noDomainsNonDefaultHint",
                          "Add a hostname, path prefix (e.g. /uk), or Umbraco site root so visitors can reach this storefront.",
                        )}
                  </p>
                </div>
              </div>
            `
          : html`
              <div class="domain-card-list">
                ${this._editDomains.map((domain, index) => {
                  const currentRootKey = (domain.umbracoRootKey ?? "").trim();
                  const hasKnownRoot =
                    !currentRootKey ||
                    this._umbracoRoots.some((r) => r.key.toLowerCase() === currentRootKey.toLowerCase());
                  const rootOptions = [
                    {
                      name: localizeTerm(
                        this,
                        "merchelloStores_rootOptionNonePath",
                        "None (match by host / path)",
                      ),
                      value: "",
                      selected: !currentRootKey,
                    },
                    ...this._umbracoRoots.map((root) => ({
                      name: `${root.name}${root.url ? ` (${root.url})` : ""}`,
                      value: root.key,
                      selected: root.key.toLowerCase() === currentRootKey.toLowerCase(),
                    })),
                    ...(!hasKnownRoot
                      ? [
                          {
                            name: localizeTerm(
                              this,
                              "merchelloStores_rootOptionCustom",
                              "Custom (%0%)",
                              currentRootKey,
                            ),
                            value: currentRootKey,
                            selected: true,
                          },
                        ]
                      : []),
                  ];

                  return html`
                    <div class="domain-card">
                      <div class="domain-card-header">
                        <div class="domain-preview">
                          <uui-icon name="icon-link"></uui-icon>
                          <code>${this._formatRoutePreview(domain.hostname, domain.pathPrefix)}</code>
                          ${domain.isPrimary
                            ? html`<uui-tag color="positive" look="secondary">${primaryLabel}</uui-tag>`
                            : nothing}
                        </div>
                        <div class="domain-card-controls">
                          <uui-toggle
                            label=${primaryLabel}
                            .checked=${domain.isPrimary}
                            ?disabled=${!this._isAdmin}
                            @change=${(e: Event) => {
                              const checked = (e.target as HTMLInputElement).checked;
                              this._editDomains = this._editDomains.map((d, idx) => ({
                                ...d,
                                isPrimary: idx === index ? checked : checked ? false : d.isPrimary,
                              }));
                            }}
                          ></uui-toggle>
                          ${this._isAdmin
                            ? html`
                                <uui-button
                                  compact
                                  look="outline"
                                  color="danger"
                                  label=${localizeTerm(this, "merchelloStores_removeDomainBinding", "Remove domain binding")}
                                  @click=${() => {
                                    this._editDomains = this._editDomains.filter((_, idx) => idx !== index);
                                  }}
                                >
                                  ${removeLabel}
                                </uui-button>
                              `
                            : nothing}
                        </div>
                      </div>

                      <div class="domain-fields-grid">
                        <div class="field">
                          <label for="domain-${index}-hostname">${localizeTerm(this, "merchelloStores_hostnameOptional", "Hostname (optional)")}</label>
                          <uui-input
                            id="domain-${index}-hostname"
                            label=${hostnameLabel}
                            placeholder=${localizeTerm(this, "merchelloStores_hostnamePlaceholderEdit", "Any host (or shop.example.com)")}
                            .value=${domain.hostname ?? ""}
                            ?disabled=${!this._isAdmin}
                            @input=${(e: Event) => {
                              this._domainsError = null;
                              const next = [...this._editDomains];
                              next[index] = { ...next[index], hostname: (e.target as HTMLInputElement).value };
                              this._editDomains = next;
                            }}
                          ></uui-input>
                        </div>
                        <div class="field">
                          <label for="domain-${index}-path-prefix">${pathPrefixLabel}</label>
                          <uui-input
                            id="domain-${index}-path-prefix"
                            label=${pathPrefixLabel}
                            placeholder="/uk"
                            .value=${domain.pathPrefix ?? ""}
                            ?disabled=${!this._isAdmin}
                            @input=${(e: Event) => {
                              this._domainsError = null;
                              const next = [...this._editDomains];
                              next[index] = { ...next[index], pathPrefix: (e.target as HTMLInputElement).value };
                              this._editDomains = next;
                            }}
                          ></uui-input>
                        </div>
                        <div class="field">
                          <label for="domain-${index}-culture">${cultureLabel}</label>
                          <uui-input
                            id="domain-${index}-culture"
                            label=${cultureLabel}
                            placeholder="en-GB"
                            .value=${domain.culture ?? ""}
                            ?disabled=${!this._isAdmin}
                            @input=${(e: Event) => {
                              this._domainsError = null;
                              const next = [...this._editDomains];
                              next[index] = { ...next[index], culture: (e.target as HTMLInputElement).value };
                              this._editDomains = next;
                            }}
                          ></uui-input>
                        </div>
                        <div class="field">
                          <label for="domain-${index}-root">${umbracoSiteRootLabel}</label>
                          ${this._isAdmin
                            ? html`
                                <uui-select
                                  id="domain-${index}-root"
                                  label=${umbracoSiteRootLabel}
                                  .options=${rootOptions}
                                  @change=${(e: Event) => {
                                    this._domainsError = null;
                                    const next = [...this._editDomains];
                                    next[index] = {
                                      ...next[index],
                                      umbracoRootKey: (e.target as HTMLSelectElement).value || null,
                                    };
                                    this._editDomains = next;
                                  }}
                                ></uui-select>
                              `
                            : html`
                                <span class="muted">
                                  ${rootOptions.find((r) => r.selected)?.name ?? noneLabel}
                                </span>
                              `}
                        </div>
                      </div>
                    </div>
                  `;
                })}
              </div>
            `}

        ${this._isAdmin
          ? html`
              <div class="form-actions form-actions-between">
                <uui-button
                  look="secondary"
                  label=${addDomainBindingLabel}
                  @click=${() => {
                    this._editDomains = [
                      ...this._editDomains,
                      {
                        hostname: "",
                        pathPrefix: "",
                        culture: "",
                        umbracoRootKey: null,
                        isPrimary: this._editDomains.length === 0,
                      },
                    ];
                  }}
                >
                  ${addDomainBindingLabel}
                </uui-button>
                <uui-button
                  look="primary"
                  color="positive"
                  label=${saveDomainsLabel}
                  .state=${this._isBusy ? "waiting" : undefined}
                  ?disabled=${this._isBusy}
                  @click=${() => void this._handleSaveDomains()}
                >
                  ${saveDomainsLabel}
                </uui-button>
              </div>
            `
          : nothing}
      </div>
    `;
  }

  private _renderCatalogTab() {
    const selectProductsLabel = localizeTerm(this, "merchelloCommon_selectProducts", "Select products");
    const removeLabel = localizeTerm(this, "merchelloCommon_remove", "Remove");
    const productFallback = localizeTerm(this, "merchelloStores_productFallback", "Product");

    return html`
      <div class="tab-content">
        <umb-property-layout
          label=${localizeTerm(this, "merchelloStores_warehouseScopeLabel", "Warehouse Scope")}
          description=${localizeTerm(
            this,
            "merchelloStores_warehouseScopeDescription",
            "Limit which warehouses can fulfil orders for this store. Leave unchecked to allow all active warehouses.",
          )}
        >
          <div slot="editor" class="scoping-editor">
            <uui-toggle
              label=${localizeTerm(
                this,
                "merchelloStores_restrictWarehousesToggle",
                "Restrict warehouses to assigned list",
              )}
              .checked=${this._editRestrictWarehouses}
              ?disabled=${!this._isAdmin}
              @change=${(e: Event) => {
                this._editRestrictWarehouses = (e.target as HTMLInputElement).checked;
              }}
            ></uui-toggle>

            ${this._warehouses.length > 0
              ? html`
                  <div class="check-card-grid ${!this._editRestrictWarehouses ? "is-dimmed" : ""}">
                    ${this._warehouses.map((warehouse) => {
                      const checked = this._editWarehouseIds.includes(warehouse.id);
                      const label =
                        warehouse.name ||
                        warehouse.code ||
                        localizeTerm(this, "merchelloStores_unnamedWarehouse", "Unnamed warehouse");
                      return html`
                        <div class="check-card ${checked ? "is-checked" : ""}">
                          <uui-checkbox
                            label=${label}
                            .checked=${checked}
                            ?disabled=${!this._isAdmin || !this._editRestrictWarehouses}
                            @change=${(e: Event) => {
                              const nextChecked = (e.target as HTMLInputElement).checked;
                              this._editWarehouseIds = nextChecked
                                ? [...new Set([...this._editWarehouseIds, warehouse.id])]
                                : this._editWarehouseIds.filter((id) => id !== warehouse.id);
                            }}
                          ></uui-checkbox>
                          ${warehouse.code ? html`<code class="inline-code">${warehouse.code}</code>` : nothing}
                        </div>
                      `;
                    })}
                  </div>
                `
              : html`<p class="hint">${localizeTerm(this, "merchelloStores_noWarehouses", "No warehouses configured yet.")}</p>`}
          </div>
        </umb-property-layout>

        <umb-property-layout
          label=${localizeTerm(this, "merchelloStores_catalogScopeLabel", "Catalogue Scope")}
          description=${localizeTerm(
            this,
            "merchelloStores_catalogScopeDescription",
            "Restrict which products appear and can be purchased in this storefront. Leave unchecked to serve the full shared catalogue.",
          )}
        >
          <div slot="editor" class="scoping-editor">
            <uui-toggle
              label=${localizeTerm(
                this,
                "merchelloStores_restrictCatalogToggle",
                "Restrict catalogue to assigned products",
              )}
              .checked=${this._editRestrictCatalog}
              ?disabled=${!this._isAdmin}
              @change=${(e: Event) => {
                this._editRestrictCatalog = (e.target as HTMLInputElement).checked;
              }}
            ></uui-toggle>

            <div class="catalog-products-header">
              <span class="field-label">
                ${localizeTerm(
                  this,
                  "merchelloStores_assignedProductsCount",
                  "Assigned Products (%0%)",
                  this._editProductRootIds.length,
                )}
              </span>
              ${this._isAdmin
                ? html`
                    <div class="row-actions">
                      ${this._editProductRootIds.length > 0
                        ? html`
                            <uui-button
                              compact
                              look="outline"
                              color="danger"
                              label=${localizeTerm(this, "merchelloStores_clearAllAssignedProducts", "Clear all assigned products")}
                              ?disabled=${!this._editRestrictCatalog || this._isBusy}
                              @click=${() => {
                                this._editProductRootIds = [];
                              }}
                            >
                              ${localizeTerm(this, "merchelloStores_clearAll", "Clear All")}
                            </uui-button>
                          `
                        : nothing}
                      ${this._canReadCatalog
                        ? html`
                            <uui-button
                              compact
                              look="secondary"
                              label=${selectProductsLabel}
                              ?disabled=${!this._editRestrictCatalog || this._isBusy}
                              @click=${() => void this._handlePickCatalogProducts()}
                            >
                              ${selectProductsLabel}
                            </uui-button>
                          `
                        : nothing}
                    </div>
                  `
                : nothing}
            </div>

            ${this._editProductRootIds.length === 0
              ? html`
                  <div class="empty-callout compact">
                    <uui-icon name="icon-box"></uui-icon>
                    <span>
                      ${this._editRestrictCatalog
                        ? localizeTerm(
                            this,
                            "merchelloStores_noAssignedProductsHint",
                            "No products assigned yet. Click Select Products above (or manage store availability on any product).",
                          )
                        : localizeTerm(
                            this,
                            "merchelloStores_catalogRestrictionOffHint",
                            "Catalogue restriction is off — this store serves the full shared catalogue.",
                          )}
                    </span>
                  </div>
                `
              : html`
                  <div class="assigned-product-list ${!this._editRestrictCatalog ? "is-dimmed" : ""}">
                    ${this._editProductRootIds.map((rootId) => {
                      const info = this._productInfoByRootId[rootId.toLowerCase()];
                      const displayName = info?.name ?? productFallback;
                      const metaParts = [info?.sku, info?.productTypeName].filter(Boolean);
                      return html`
                        <div class="assigned-product-row">
                          <div class="assigned-product-info">
                            <strong>${displayName}</strong>
                            ${metaParts.length > 0
                              ? html`<span class="sub-code">${metaParts.join(" · ")}</span>`
                              : nothing}
                          </div>
                          ${this._isAdmin
                            ? html`
                                <uui-button
                                  compact
                                  look="outline"
                                  color="danger"
                                  label=${localizeTerm(this, "merchelloShared_removeNamedItem", "Remove %0%", displayName)}
                                  ?disabled=${!this._editRestrictCatalog || this._isBusy}
                                  @click=${() => this._removeCatalogProduct(rootId)}
                                >
                                  ${removeLabel}
                                </uui-button>
                              `
                            : nothing}
                        </div>
                      `;
                    })}
                  </div>
                `}
          </div>
        </umb-property-layout>

        ${this._isAdmin
          ? html`
              <div class="form-actions form-actions-end">
                <uui-button
                  look="primary"
                  color="positive"
                  label=${localizeTerm(
                    this,
                    "merchelloStores_saveCatalogWarehousesLabel",
                    "Save catalogue and warehouse scoping",
                  )}
                  .state=${this._isBusy ? "waiting" : undefined}
                  ?disabled=${this._isBusy}
                  @click=${() => void this._handleSaveCatalogAndWarehouses()}
                >
                  ${localizeTerm(
                    this,
                    "merchelloStores_saveCatalogWarehouses",
                    "Save Catalogue & Warehouses",
                  )}
                </uui-button>
              </div>
            `
          : nothing}
      </div>
    `;
  }

  private _renderProvidersTab(store: StoreDetailDto) {
    const storeOverrideLabel = localizeTerm(this, "merchelloStores_storeOverride", "Store Override");
    const inheritsGlobalLabel = localizeTerm(
      this,
      "merchelloStores_inheritsGlobal",
      "Inherits Global",
    );
    const overrideUnusedLabel = localizeTerm(
      this,
      "merchelloStores_overrideUnused",
      "Uses Global: override not used",
    );
    const copyWebhookUrlLabel = localizeTerm(
      this,
      "merchelloStores_copyWebhookUrl",
      "Copy webhook URL",
    );
    const copyLabel = localizeTerm(this, "merchelloCommon_copy", "Copy");
    const revertToGlobalLabel = localizeTerm(
      this,
      "merchelloStores_revertToGlobal",
      "Revert to Global",
    );

    return html`
      <div class="tab-content">
        <div class="providers-banner">
          <div class="providers-banner-text">
            <strong>${localizeTerm(this, "merchelloStores_providersBannerTitle", "Global inheritance with store-level overrides")}</strong>
            <p>
              ${store.isDefault
                ? localizeTerm(
                    this,
                    "merchelloStores_providersBannerDefaultBody",
                    "The default store always uses the global provider settings. What you change in Providers while switched into %0% also applies to every store without settings of its own.",
                    store.displayName,
                  )
                : localizeTerm(
                    this,
                    "merchelloStores_providersBannerBody",
                    "Providers inherit Global credentials by default. Open Providers while switched into %0% to create a store-specific override, or revert overrides back to Global below.",
                    store.displayName,
                  )}
            </p>
          </div>
          ${store.isActive
            ? html`
                <uui-button
                  look="secondary"
                  label=${localizeTerm(this, "merchelloStores_configureProvidersFor", "Configure providers for %0%", store.displayName)}
                  @click=${() => void this._handleOpenStoreProviders(store)}
                >
                  ${localizeTerm(this, "merchelloStores_configureProviders", "Configure Providers")}
                </uui-button>
              `
            : nothing}
        </div>

        ${store.providerOverrides.length === 0
          ? html`<p class="hint">${localizeTerm(this, "merchelloStores_noProviders", "No providers configured yet.")}</p>`
          : html`
              <div class="table-container">
                <uui-table>
                  <uui-table-head>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_type", "Type")}</uui-table-head-cell>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloStores_colProvider", "Provider")}</uui-table-head-cell>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloStores_colSource", "Source")}</uui-table-head-cell>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloStores_colWebhookUrl", "Store Webhook URL")}</uui-table-head-cell>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_actions", "Actions")}</uui-table-head-cell>
                  </uui-table-head>
                  ${store.providerOverrides.map(
                    (item) => html`
                      <uui-table-row>
                        <uui-table-cell>${item.providerType}</uui-table-cell>
                        <uui-table-cell>
                          <strong>${item.displayName}</strong>
                          <div class="sub-code"><code>${item.providerKey}</code></div>
                        </uui-table-cell>
                        <uui-table-cell>
                          <uui-tag
                            color=${item.hasStoreOverride ? "warning" : "default"}
                            look="secondary"
                          >
                            ${item.isStoreOverrideUnused
                              ? overrideUnusedLabel
                              : item.hasStoreOverride
                                ? storeOverrideLabel
                                : inheritsGlobalLabel}
                          </uui-tag>
                        </uui-table-cell>
                        <uui-table-cell>
                          ${item.storeWebhookPath
                            ? html`
                                <div class="webhook-cell">
                                  <code>${item.storeWebhookPath}</code>
                                  <uui-button
                                    compact
                                    look="outline"
                                    label=${copyWebhookUrlLabel}
                                    @click=${() => void this._handleCopyWebhookUrl(item.storeWebhookPath!)}
                                  >
                                    ${copyLabel}
                                  </uui-button>
                                </div>
                              `
                            : html`<span class="muted">—</span>`}
                        </uui-table-cell>
                        <uui-table-cell>
                          ${item.hasStoreOverride && this._canManageProviders
                            ? html`
                                <uui-button
                                  compact
                                  look="outline"
                                  color="warning"
                                  label=${revertToGlobalLabel}
                                  ?disabled=${this._isBusy}
                                  @click=${() =>
                                    void this._handleRevertProviderOverride(
                                      item.providerType,
                                      item.providerKey,
                                    )}
                                >
                                  ${revertToGlobalLabel}
                                </uui-button>
                              `
                            : html`<span class="muted">—</span>`}
                        </uui-table-cell>
                      </uui-table-row>
                    `,
                  )}
                </uui-table>
              </div>
            `}
      </div>
    `;
  }

  static override readonly styles = [
    merchelloTableStyles,
    css`
    :host {
      display: block;
      padding: var(--uui-size-layout-1, 20px);
    }

    .error-banner {
      display: flex;
      align-items: center;
      flex-wrap: wrap;
      gap: var(--uui-size-space-3, 12px);
      padding: var(--uui-size-space-3, 12px) var(--uui-size-space-4, 16px);
      margin-bottom: var(--uui-size-space-4, 16px);
      border-radius: var(--uui-border-radius, 4px);
      background: var(--uui-color-danger-standalone);
      color: var(--uui-color-danger-contrast);
      font-size: var(--uui-type-small-size, 0.875rem);
    }

    .error-banner span {
      flex: 1 1 200px;
    }

    .stores-layout {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-layout-1, 20px);
    }

    .intro,
    .hint {
      margin: 0 0 var(--uui-size-space-4, 16px);
      color: var(--uui-color-text-alt, #6b7280);
      font-size: var(--uui-type-small-size, 0.875rem);
      line-height: 1.5;
    }

    .loading-row {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-3, 12px);
      padding: var(--uui-size-space-4, 16px) 0;
    }

    .header-actions,
    .form-actions {
      display: flex;
      align-items: center;
      flex-wrap: wrap;
      gap: var(--uui-size-space-2, 8px);
    }

    .row-actions {
      display: flex;
      align-items: center;
      flex-wrap: nowrap;
      white-space: nowrap;
      gap: 6px;
    }

    .form-actions {
      margin-top: var(--uui-size-space-4, 16px);
      padding-top: var(--uui-size-space-4, 16px);
      border-top: 1px solid var(--uui-color-divider, #e9e9eb);
    }

    .form-actions-end {
      justify-content: flex-end;
    }

    .form-actions-between {
      justify-content: space-between;
    }

    uui-table-row.selected-row {
      background: color-mix(in srgb, var(--uui-color-selected, #3544b1) 6%, transparent);
    }

    .store-cell {
      display: flex;
      flex-direction: column;
      gap: 2px;
    }

    .store-title-line {
      display: flex;
      align-items: center;
      flex-wrap: nowrap;
      gap: 6px;
      white-space: nowrap;
    }

    .store-sub-line {
      display: flex;
      align-items: center;
      gap: 6px;
    }

    .tabular-cell {
      font-variant-numeric: tabular-nums;
      white-space: nowrap;
    }

    .routing-chips {
      display: flex;
      align-items: center;
      flex-wrap: wrap;
      gap: 6px;
    }

    .route-chip {
      display: inline-block;
      padding: 2px 8px;
      border-radius: var(--uui-border-radius, 3px);
      background: var(--uui-color-surface-alt, #f4f4f6);
      border: 1px solid var(--uui-color-border, #e5e5e8);
      font-size: 0.78rem;
      color: var(--uui-color-text, #1b264f);
    }

    .routing-fallback {
      font-size: 0.82rem;
      color: var(--uui-color-text-alt, #6b7280);
      white-space: nowrap;
    }

    .create-sections {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-5, 20px);
    }

    .create-section {
      padding: var(--uui-size-space-4, 16px);
      border: 1px solid var(--uui-color-border, #e5e5e8);
      border-radius: var(--uui-border-radius, 4px);
      background: var(--uui-color-surface-alt, #fafafb);
    }

    .section-heading {
      margin: 0 0 var(--uui-size-space-3, 12px);
      font-size: 0.85rem;
      font-weight: 700;
      text-transform: uppercase;
      letter-spacing: 0.04em;
      color: var(--uui-color-text-alt, #6b7280);
    }

    .form-grid {
      display: grid;
      grid-template-columns: repeat(auto-fit, minmax(240px, 1fr));
      gap: var(--uui-size-space-4, 16px);
    }

    .field {
      display: flex;
      flex-direction: column;
      gap: 6px;
    }

    .field label {
      font-size: 0.82rem;
      font-weight: 600;
      color: var(--uui-color-text, #1b264f);
    }

    .field-hint {
      font-size: 0.76rem;
      color: var(--uui-color-text-alt, #6b7280);
    }

    .field uui-input,
    .field uui-select,
    .full-input {
      width: 100%;
    }

    .route-preview-line {
      margin-top: var(--uui-size-space-3, 12px);
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2, 8px);
      font-size: 0.82rem;
      color: var(--uui-color-text-alt, #6b7280);
    }

    .inspector-headline {
      display: flex;
      align-items: center;
      flex-wrap: wrap;
      gap: var(--uui-size-space-2, 8px);
    }

    .headline-key {
      font-size: 0.8rem;
      font-weight: 500;
      padding: 2px 6px;
      border-radius: var(--uui-border-radius, 3px);
      background: var(--uui-color-surface-alt, #f4f4f6);
      border: 1px solid var(--uui-color-border, #e5e5e8);
      color: var(--uui-color-text-alt, #6b7280);
    }

    .inspector-tabs {
      margin-bottom: var(--uui-size-space-4, 16px);
    }

    .toggle-stack {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-3, 12px);
    }

    .check-card-grid {
      display: grid;
      grid-template-columns: repeat(auto-fill, minmax(220px, 1fr));
      gap: var(--uui-size-space-2, 8px);
    }

    .check-card-grid.is-dimmed,
    .assigned-product-list.is-dimmed {
      opacity: 0.55;
    }

    .check-card {
      display: flex;
      align-items: center;
      justify-content: space-between;
      gap: var(--uui-size-space-2, 8px);
      padding: var(--uui-size-space-2, 8px) var(--uui-size-space-3, 12px);
      border: 1px solid var(--uui-color-border, #e5e5e8);
      border-radius: var(--uui-border-radius, 4px);
      background: var(--uui-color-surface, #fff);
    }

    .check-card.is-checked {
      border-color: color-mix(in srgb, var(--uui-color-interactive, #3544b1) 45%, var(--uui-color-border, #e5e5e8));
      background: color-mix(in srgb, var(--uui-color-interactive, #3544b1) 4%, var(--uui-color-surface, #fff));
    }

    .empty-callout {
      display: flex;
      align-items: flex-start;
      gap: var(--uui-size-space-3, 12px);
      padding: var(--uui-size-space-4, 16px);
      border: 1px dashed var(--uui-color-border-emphasis, #c8c7cc);
      border-radius: var(--uui-border-radius, 4px);
      background: var(--uui-color-surface-alt, #fafafb);
      color: var(--uui-color-text-alt, #6b7280);
      font-size: var(--uui-type-small-size, 0.875rem);
    }

    .empty-callout.compact {
      align-items: center;
      padding: var(--uui-size-space-3, 12px);
    }

    .empty-callout strong {
      color: var(--uui-color-text, #1b264f);
      display: block;
      margin-bottom: 4px;
    }

    .empty-callout p {
      margin: 0;
    }

    .domain-card-list {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-3, 12px);
    }

    .domain-card {
      padding: var(--uui-size-space-4, 16px);
      border: 1px solid var(--uui-color-border, #e5e5e8);
      border-radius: var(--uui-border-radius, 4px);
      background: var(--uui-color-surface-alt, #fafafb);
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-3, 12px);
    }

    .domain-card-header {
      display: flex;
      align-items: center;
      justify-content: space-between;
      flex-wrap: wrap;
      gap: var(--uui-size-space-2, 8px);
      padding-bottom: var(--uui-size-space-2, 8px);
      border-bottom: 1px solid var(--uui-color-divider, #e9e9eb);
    }

    .domain-preview {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2, 8px);
      font-size: 0.85rem;
    }

    .domain-card-controls {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-3, 12px);
    }

    .domain-fields-grid {
      display: grid;
      grid-template-columns: repeat(auto-fit, minmax(190px, 1fr));
      gap: var(--uui-size-space-3, 12px);
    }

    .scoping-editor {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-3, 12px);
    }

    .catalog-products-header {
      display: flex;
      align-items: center;
      justify-content: space-between;
      gap: var(--uui-size-space-3, 12px);
      margin-top: var(--uui-size-space-2, 6px);
    }

    .field-label {
      font-size: 0.85rem;
      font-weight: 600;
      color: var(--uui-color-text, #1b264f);
    }

    .assigned-product-list {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-2, 8px);
    }

    .assigned-product-row {
      display: flex;
      align-items: center;
      justify-content: space-between;
      gap: var(--uui-size-space-3, 12px);
      padding: var(--uui-size-space-2, 8px) var(--uui-size-space-3, 12px);
      border: 1px solid var(--uui-color-border, #e9e9eb);
      border-radius: var(--uui-border-radius, 4px);
      background: var(--uui-color-surface, #fff);
    }

    .assigned-product-info {
      display: flex;
      flex-direction: column;
      gap: 2px;
      min-width: 0;
    }

    .providers-banner {
      display: flex;
      align-items: center;
      justify-content: space-between;
      flex-wrap: wrap;
      gap: var(--uui-size-space-4, 16px);
      margin-bottom: var(--uui-size-space-4, 16px);
      padding: var(--uui-size-space-4, 16px);
      border: 1px solid var(--uui-color-border, #e5e5e8);
      border-radius: var(--uui-border-radius, 4px);
      background: var(--uui-color-surface-alt, #fafafb);
    }

    .providers-banner-text {
      flex: 1;
      min-width: 240px;
    }

    .providers-banner-text strong {
      display: block;
      margin-bottom: 4px;
      color: var(--uui-color-text, #1b264f);
    }

    .providers-banner-text p {
      margin: 0;
      font-size: var(--uui-type-small-size, 0.875rem);
      color: var(--uui-color-text-alt, #6b7280);
      line-height: 1.5;
    }

    .webhook-cell {
      display: flex;
      align-items: center;
      flex-wrap: nowrap;
      gap: var(--uui-size-space-2, 8px);
    }

    .webhook-cell code {
      word-break: break-all;
      font-size: 0.78rem;
    }

    .webhook-cell uui-button {
      flex-shrink: 0;
    }

    .inline-code,
    .sub-code {
      font-size: 0.76rem;
      color: var(--uui-color-text-alt, #6b7280);
    }

    .muted {
      color: var(--uui-color-text-alt, #6b7280);
    }
  `,
  ];
}

export default MerchelloStoresListElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-stores-list": MerchelloStoresListElement;
  }
}
