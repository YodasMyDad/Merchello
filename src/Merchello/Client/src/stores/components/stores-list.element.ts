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
  StoreDetailDto,
  StoreDomainInputDto,
  StoreSummaryDto,
  StoreUmbracoRootOptionDto,
  StoreUserGroupOptionDto,
} from "@stores/types/store.types.js";
import { formatStoreModeLabel, toNumericStoreMode } from "@stores/types/store.types.js";
import { MerchelloActiveStoreController } from "@stores/controllers/active-store.controller.js";
import { ALL_STORES_TOKEN, refreshAccessibleStores, setActiveStore } from "@stores/services/active-store.store.js";
import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import { MerchelloPermissionsController } from "@permissions/controllers/permissions.controller.js";
import { MERCHELLO_PRODUCT_PICKER_MODAL } from "@shared/product-picker/product-picker-modal.token.js";
import { navigateToProviders, navigateToStoreSettings } from "@shared/utils/navigation.js";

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
  @state() private _editDomains: StoreDomainInputDto[] = [];

  // Catalog & Warehouses draft state
  @state() private _editRestrictCatalog = false;
  @state() private _editProductRootIds: string[] = [];
  @state() private _editRestrictWarehouses = false;
  @state() private _editWarehouseIds: string[] = [];

  #notificationContext?: UmbNotificationContext;
  #modalManager?: UmbModalManagerContext;
  #permissions = new MerchelloPermissionsController(this);
  #storeController = new MerchelloActiveStoreController(this);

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
    const [storesResult, warehousesResult, optionsResult, productsResult, currenciesResult, countriesResult] =
      await Promise.all([
        MerchelloApi.getStores(true),
        MerchelloApi.getWarehousesList(),
        MerchelloApi.getStoreManagementOptions(),
        MerchelloApi.getProducts({ page: 1, pageSize: 200, ignoreStoreCatalogFilter: true }),
        MerchelloApi.getCurrencies(),
        MerchelloApi.getCountries(),
      ]);
    if (!this.isConnected) return;
    this._isLoading = false;

    if (storesResult.error) {
      this.#notificationContext?.peek("danger", {
        data: { headline: "Error", message: storesResult.error.message },
      });
      return;
    }

    this._stores = storesResult.data ?? [];
    this._warehouses = warehousesResult.data ?? [];
    this._userGroups = optionsResult.data?.userGroups ?? [];
    this._umbracoRoots = optionsResult.data?.umbracoRoots ?? [];
    this._currencies = currenciesResult.data ?? [];
    this._countries = countriesResult.data ?? [];

    const infoMap: Record<string, { name: string; sku?: string | null; productTypeName?: string | null }> = {
      ...this._productInfoByRootId,
    };
    for (const item of productsResult.data?.items ?? []) {
      if (item.productRootId && item.rootName) {
        infoMap[item.productRootId.toLowerCase()] = {
          name: item.rootName,
          sku: item.sku,
          productTypeName: item.productTypeName,
        };
      }
    }
    this._productInfoByRootId = infoMap;

    if (this._selectedStore) {
      await this._selectStore(this._selectedStore.id, false);
    }
  }

  private async _selectStore(storeId: string, resetTabIfChanged = true): Promise<void> {
    const isDifferentStore = this._selectedStore?.id.toLowerCase() !== storeId.toLowerCase();
    this._isBusy = true;
    const { data, error } = await MerchelloApi.getStore(storeId);
    if (!this.isConnected) return;
    this._isBusy = false;

    if (error || !data) {
      this.#notificationContext?.peek("danger", {
        data: { headline: "Error", message: error?.message ?? "Unable to load store details." },
      });
      return;
    }

    if (resetTabIfChanged && isDifferentStore) {
      this._activeTab = "general";
    }

    this._selectedStore = data;
    this._editDisplayName = data.displayName;
    this._editIsActive = data.isActive;
    this._editIsDefault = data.isDefault;
    this._editSortOrder = data.sortOrder;
    this._editStoreMode = toNumericStoreMode(data.storeMode);
    this._editAllowedGroupKeys = [...(data.allowedUserGroupKeys ?? [])];
    this._editDomains = (data.domains ?? []).map((d) => ({
      umbracoRootKey: d.umbracoRootKey,
      hostname: d.hostname,
      pathPrefix: d.pathPrefix,
      culture: d.culture,
      isPrimary: d.isPrimary,
    }));
    this._editRestrictCatalog = data.restrictCatalogToAssignedProducts;
    this._editProductRootIds = [...(data.assignedProductRootIds ?? [])];
    this._editRestrictWarehouses = data.restrictWarehousesToAssigned;
    this._editWarehouseIds = [...(data.assignedWarehouseIds ?? [])];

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
      return "Matches by Umbraco root or default fallback";
    }
    if (!hasExplicitHost) {
      return `Any host · ${prefixPart}`;
    }
    return `${cleanHost}${prefixPart || "/"}`;
  }

  private async _handleCreateStore(): Promise<void> {
    const displayName = this._createName.trim();
    const storeKey = (this._createKey.trim() || this._slugifyStoreKey(displayName)).toLowerCase();
    if (!displayName || !storeKey) {
      this.#notificationContext?.peek("warning", {
        data: { headline: "Validation", message: "Display Name and Store Key are required." },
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
        data: { headline: "Failed to create store", message: error?.message ?? "Unknown error" },
      });
      return;
    }

    this.#notificationContext?.peek("positive", {
      data: { headline: "Store created", message: `${data.displayName} (${data.storeKey})` },
    });
    this._showCreateForm = false;
    this._resetCreateForm();
    await refreshAccessibleStores();
    await this._loadInitial();
    await this._selectStore(data.id);
  }

  private async _handlePickCatalogProducts(): Promise<void> {
    if (!this.#modalManager || !this._selectedStore) return;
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
    const { data, error } = await MerchelloApi.updateStoreMetadata(this._selectedStore.id, {
      displayName: this._editDisplayName.trim(),
      isActive: this._editIsActive,
      isDefault: this._editIsDefault,
      sortOrder: this._editSortOrder,
      storeMode: this._editStoreMode,
      allowedUserGroupKeys: this._editAllowedGroupKeys,
    });
    if (!this.isConnected) return;
    this._isBusy = false;

    if (error || !data) {
      this.#notificationContext?.peek("danger", {
        data: { headline: "Failed to update store", message: error?.message ?? "Unknown error" },
      });
      return;
    }

    this.#notificationContext?.peek("positive", {
      data: { headline: "Store updated", message: data.displayName },
    });
    await refreshAccessibleStores();
    await this._loadInitial();
  }

  private async _handleArchiveStore(store: StoreSummaryDto): Promise<void> {
    if (store.isDefault) return;
    if (this.#modalManager) {
      const modal = this.#modalManager.open(this, UMB_CONFIRM_MODAL, {
        data: {
          headline: "Archive Store",
          content: `Archive "${store.displayName}" (${store.storeKey})? Customers will no longer be routed to this store until it is reactivated.`,
          confirmLabel: "Archive",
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
        data: { headline: "Failed to archive store", message: error.message },
      });
      return;
    }

    this.#notificationContext?.peek("positive", {
      data: { headline: "Store archived", message: store.displayName },
    });
    if (this._selectedStore?.id === store.id) {
      this._selectedStore = null;
    }
    await refreshAccessibleStores();
    await this._loadInitial();
  }

  private async _handleReactivateStore(store: StoreSummaryDto): Promise<void> {
    this._isBusy = true;
    const { error } = await MerchelloApi.updateStoreMetadata(store.id, {
      displayName: store.displayName,
      isActive: true,
      isDefault: store.isDefault,
      sortOrder: store.sortOrder,
      storeMode: toNumericStoreMode(store.storeMode),
      allowedUserGroupKeys: store.allowedUserGroupKeys,
    });
    if (!this.isConnected) return;
    this._isBusy = false;

    if (error) {
      this.#notificationContext?.peek("danger", {
        data: { headline: "Failed to reactivate store", message: error.message },
      });
      return;
    }

    this.#notificationContext?.peek("positive", {
      data: { headline: "Store reactivated", message: store.displayName },
    });
    await refreshAccessibleStores();
    await this._loadInitial();
  }

  private async _handleSaveDomains(): Promise<void> {
    if (!this._selectedStore) return;
    this._isBusy = true;
    const cleaned = this._editDomains
      .map((d) => ({
        umbracoRootKey: d.umbracoRootKey?.trim() || null,
        hostname: d.hostname?.trim() || null,
        pathPrefix: d.pathPrefix?.trim() || null,
        culture: d.culture?.trim() || null,
        isPrimary: d.isPrimary,
      }))
      .filter((d) => d.umbracoRootKey || d.hostname || d.pathPrefix);

    const { error } = await MerchelloApi.setStoreDomains(this._selectedStore.id, cleaned);
    if (!this.isConnected) return;
    this._isBusy = false;

    if (error) {
      this.#notificationContext?.peek("danger", {
        data: { headline: "Failed to save domains", message: error.message },
      });
      return;
    }

    this.#notificationContext?.peek("positive", {
      data: { headline: "Domains saved", message: `${cleaned.length} binding(s) updated.` },
    });
    await this._loadInitial();
  }

  private async _handleSaveCatalogAndWarehouses(): Promise<void> {
    if (!this._selectedStore) return;
    this._isBusy = true;

    // Run catalog and warehouse updates sequentially so SQLite never hits a concurrent write lock
    // updating the same merchelloStores row in parallel.
    const catalogRes = await MerchelloApi.setStoreCatalog(this._selectedStore.id, {
      restrictCatalogToAssignedProducts: this._editRestrictCatalog,
      productRootIds: this._editProductRootIds,
    });

    if (!this.isConnected) return;
    if (catalogRes.error) {
      this._isBusy = false;
      this.#notificationContext?.peek("danger", {
        data: {
          headline: "Failed to save catalog scoping",
          message: catalogRes.error.message,
        },
      });
      return;
    }

    const warehouseRes = await MerchelloApi.setStoreWarehouses(this._selectedStore.id, {
      restrictWarehousesToAssigned: this._editRestrictWarehouses,
      warehouseIds: this._editWarehouseIds,
    });

    if (!this.isConnected) return;
    this._isBusy = false;

    if (warehouseRes.error) {
      this.#notificationContext?.peek("danger", {
        data: {
          headline: "Failed to save warehouse scoping",
          message: warehouseRes.error.message,
        },
      });
      return;
    }

    this.#notificationContext?.peek("positive", {
      data: { headline: "Catalog & Warehouses updated", message: this._selectedStore.displayName },
    });
    await this._loadInitial();
  }

  private async _handleRevertProviderOverride(providerType: string, providerKey: string): Promise<void> {
    if (!this._selectedStore) return;
    if (this.#modalManager) {
      const modal = this.#modalManager.open(this, UMB_CONFIRM_MODAL, {
        data: {
          headline: "Revert Provider Override",
          content: `Revert "${providerKey}" (${providerType}) for "${this._selectedStore.displayName}" back to inherited Global configuration? Store-specific credentials and settings for this provider will be deleted.`,
          confirmLabel: "Revert to Global",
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
        data: { headline: "Revert failed", message: error.message },
      });
      return;
    }

    this.#notificationContext?.peek("positive", {
      data: { headline: "Reverted to Global", message: `${providerKey} now inherits Global config.` },
    });
    await this._selectStore(this._selectedStore.id, false);
  }

  private async _handleCopyWebhookUrl(path: string): Promise<void> {
    const fullUrl =
      typeof window !== "undefined" ? `${window.location.origin}${path}` : path;
    try {
      await navigator.clipboard.writeText(fullUrl);
      this.#notificationContext?.peek("positive", {
        data: { headline: "Copied webhook URL", message: fullUrl },
      });
    } catch {
      this.#notificationContext?.peek("warning", {
        data: { headline: "Webhook URL", message: fullUrl },
      });
    }
  }

  private async _handleSwitchToStore(store: StoreSummaryDto): Promise<void> {
    await setActiveStore(store.id);
    this.#notificationContext?.peek("positive", {
      data: { headline: "Active store switched", message: `${store.displayName} (${store.storeCurrencyCode})` },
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
        return html`<span class="muted">${store.domainCount} binding(s)</span>`;
      }
      return html`
        <span class="routing-fallback">
          ${store.isDefault ? "Default (/)" : "No route bound"}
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

    return html`
      <div class="stores-layout">
        ${this._showCreateForm ? this._renderCreateForm() : nothing}

        <uui-box headline=${`Storefronts (${activeCount})`}>
          <div slot="header-actions" class="header-actions">
            ${this._canWriteSettings
              ? html`
                  <uui-button
                    look=${this._showCreateForm ? "secondary" : "primary"}
                    color=${this._showCreateForm ? "default" : "positive"}
                    label=${this._showCreateForm ? "Close create store form" : "Create store"}
                    @click=${() => {
                      this._showCreateForm = !this._showCreateForm;
                      this._resetCreateForm();
                    }}
                  >
                    ${this._showCreateForm ? "Cancel" : "Create Store"}
                  </uui-button>
                `
              : nothing}
          </div>

          <p class="intro">
            Define each storefront's routing, catalog &amp; warehouse scope, staff access, and provider overrides here.
            Use <strong>Settings</strong> on any store (or <strong>Store Settings</strong> in the sidebar) to configure that store's branding, currency, policies, checkout customization, and emails.
          </p>

          ${this._isLoading
            ? html`<div class="loading-row"><uui-loader-circle></uui-loader-circle> Loading stores...</div>`
            : html`
                <uui-table>
                  <uui-table-head>
                    <uui-table-head-cell>Store</uui-table-head-cell>
                    <uui-table-head-cell>Routing</uui-table-head-cell>
                    <uui-table-head-cell>Currency</uui-table-head-cell>
                    <uui-table-head-cell>Mode</uui-table-head-cell>
                    <uui-table-head-cell>Status</uui-table-head-cell>
                    <uui-table-head-cell>Actions</uui-table-head-cell>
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
                                ? html`<uui-tag color="positive" look="primary">Default</uui-tag>`
                                : nothing}
                            </div>
                            <div class="store-sub-line">
                              <code class="sub-code">${store.storeKey}</code>
                              ${isSidebarCurrent
                                ? html`<uui-tag color="default" look="secondary">Active</uui-tag>`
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
                            ${store.isActive ? "Active" : "Archived"}
                          </uui-tag>
                        </uui-table-cell>
                        <uui-table-cell>
                          <div class="row-actions">
                            <uui-button
                              compact
                              look=${isSelected ? "primary" : "secondary"}
                              label="Manage ${store.displayName}"
                              @click=${() => void this._selectStore(store.id)}
                            >
                              Manage
                            </uui-button>
                            ${store.isActive
                              ? html`
                                  <uui-button
                                    compact
                                    look="outline"
                                    label="Configure settings for ${store.displayName}"
                                    @click=${() => void this._handleOpenStoreSettings(store)}
                                  >
                                    Settings
                                  </uui-button>
                                `
                              : nothing}
                            ${store.isActive && isMultiStore && !isSidebarCurrent
                              ? html`
                                  <uui-button
                                    compact
                                    look="outline"
                                    label="Switch active sidebar store to ${store.displayName}"
                                    @click=${() => void this._handleSwitchToStore(store)}
                                  >
                                    Switch
                                  </uui-button>
                                `
                              : nothing}
                            ${this._canWriteSettings && !store.isDefault && store.isActive
                              ? html`
                                  <uui-button
                                    compact
                                    look="outline"
                                    color="danger"
                                    label="Archive ${store.displayName}"
                                    ?disabled=${this._isBusy}
                                    @click=${() => void this._handleArchiveStore(store)}
                                  >
                                    Archive
                                  </uui-button>
                                `
                              : nothing}
                            ${this._canWriteSettings && !store.isActive
                              ? html`
                                  <uui-button
                                    compact
                                    look="outline"
                                    color="positive"
                                    label="Reactivate ${store.displayName}"
                                    ?disabled=${this._isBusy}
                                    @click=${() => void this._handleReactivateStore(store)}
                                  >
                                    Reactivate
                                  </uui-button>
                                `
                              : nothing}
                          </div>
                        </uui-table-cell>
                      </uui-table-row>
                    `;
                  })}
                </uui-table>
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
      { name: "Simple (Single shipping location)", value: "0", selected: this._createMode === 0 },
      { name: "Enterprise (Multi-warehouse & 3PL)", value: "1", selected: this._createMode === 1 },
    ];

    const cloneOptions = [
      { name: "Start fresh (recommended)", value: "", selected: !this._createCloneFromId },
      ...this._stores.map((store) => ({
        name: `${store.displayName} (${store.storeKey})`,
        value: store.id,
        selected: this._createCloneFromId === store.id,
      })),
    ];

    const rootOptions = [
      { name: "None (match by host / path prefix)", value: "", selected: !this._createUmbracoRootKey },
      ...this._umbracoRoots.map((root) => ({
        name: `${root.name}${root.url ? ` (${root.url})` : ""}`,
        value: root.key,
        selected: this._createUmbracoRootKey.toLowerCase() === root.key.toLowerCase(),
      })),
    ];

    return html`
      <uui-box headline="Create New Store" class="create-store-box">
        <div slot="header-actions">
          <uui-button
            look="secondary"
            compact
            label="Close create store form"
            @click=${() => {
              this._showCreateForm = false;
              this._resetCreateForm();
            }}
          >
            Cancel
          </uui-button>
        </div>

        <p class="intro">
          Create an isolated storefront with its own currency, checkout branding, domains, policies, emails, and optional catalog/warehouse scope.
        </p>

        <div class="create-sections">
          <div class="create-section">
            <h4 class="section-heading">Identity &amp; Defaults</h4>
            <div class="form-grid">
              <div class="field">
                <label>Display Name *</label>
                <uui-input
                  label="Display Name"
                  placeholder="UK Flagship"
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
                <label>Store Key (URL &amp; webhook slug) *</label>
                <uui-input
                  label="Store Key"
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
                <label>Store Currency</label>
                <uui-select
                  label="Store Currency"
                  .options=${currencyOptions}
                  @change=${(e: Event) => {
                    this._createCurrency = (e.target as HTMLSelectElement).value || "USD";
                  }}
                ></uui-select>
              </div>
              <div class="field">
                <label>Default Shipping Country</label>
                <uui-select
                  label="Default Shipping Country"
                  .options=${countryOptions}
                  @change=${(e: Event) => {
                    this._createCountry = (e.target as HTMLSelectElement).value || "US";
                  }}
                ></uui-select>
              </div>
              <div class="field">
                <label>Store Mode</label>
                <uui-select
                  label="Store Mode"
                  .options=${modeOptions}
                  @change=${(e: Event) => {
                    this._createMode = Number((e.target as HTMLSelectElement).value) === 1 ? 1 : 0;
                  }}
                ></uui-select>
              </div>
              <div class="field">
                <label>Clone Settings From</label>
                <uui-select
                  label="Clone Settings From"
                  .options=${cloneOptions}
                  @change=${(e: Event) => {
                    this._createCloneFromId = (e.target as HTMLSelectElement).value;
                  }}
                ></uui-select>
                <span class="field-hint">Excludes orders, customers, and provider secrets.</span>
              </div>
            </div>
          </div>

          <div class="create-section">
            <h4 class="section-heading">Initial Storefront Routing (Optional)</h4>
            <div class="form-grid">
              <div class="field">
                <label>Hostname</label>
                <uui-input
                  label="Initial Hostname"
                  placeholder="Leave blank for any host (or shop.example.co.uk)"
                  .value=${this._createHostname}
                  @input=${(e: Event) => {
                    this._createHostname = (e.target as HTMLInputElement).value;
                  }}
                ></uui-input>
              </div>
              <div class="field">
                <label>Path Prefix</label>
                <uui-input
                  label="Initial Path Prefix"
                  placeholder="/uk"
                  .value=${this._createPathPrefix}
                  @input=${(e: Event) => {
                    this._createPathPrefix = (e.target as HTMLInputElement).value;
                  }}
                ></uui-input>
              </div>
              <div class="field">
                <label>Umbraco Site Root</label>
                <uui-select
                  label="Umbraco Site Root"
                  .options=${rootOptions}
                  @change=${(e: Event) => {
                    this._createUmbracoRootKey = (e.target as HTMLSelectElement).value;
                  }}
                ></uui-select>
              </div>
            </div>
            <div class="route-preview-line">
              <uui-icon name="icon-link"></uui-icon>
              <span>Route preview: <code>${this._formatRoutePreview(this._createHostname, this._createPathPrefix)}</code></span>
            </div>
          </div>
        </div>

        <div class="form-actions form-actions-end">
          <uui-button
            look="secondary"
            label="Cancel creating store"
            @click=${() => {
              this._showCreateForm = false;
              this._resetCreateForm();
            }}
          >
            Cancel
          </uui-button>
          <uui-button
            look="primary"
            color="positive"
            label="Save new store"
            .state=${this._isBusy ? "waiting" : undefined}
            ?disabled=${this._isBusy}
            @click=${() => void this._handleCreateStore()}
          >
            Create Store
          </uui-button>
        </div>
      </uui-box>
    `;
  }

  private _renderSelectedStoreDetail(store: StoreDetailDto) {
    const overrideCount = store.providerOverrides.filter((p) => p.hasStoreOverride).length;
    return html`
      <uui-box class="store-inspector">
        <div slot="headline" class="inspector-headline">
          <uui-icon name="icon-globe-alt"></uui-icon>
          <span>${store.displayName}</span>
          <code class="headline-key">${store.storeKey}</code>
          <uui-tag look="secondary">${store.storeCurrencyCode} (${store.storeCurrencySymbol})</uui-tag>
          ${store.isDefault
            ? html`<uui-tag color="positive" look="primary">Default</uui-tag>`
            : nothing}
        </div>

        <div slot="header-actions" class="header-actions">
          ${store.isActive
            ? html`
                <uui-button
                  compact
                  look="secondary"
                  label="Open Store Settings for ${store.displayName}"
                  @click=${() => void this._handleOpenStoreSettings(store)}
                >
                  <uui-icon name="icon-settings"></uui-icon>
                  Store Settings
                </uui-button>
                <uui-button
                  compact
                  look="secondary"
                  label="Customize Checkout for ${store.displayName}"
                  @click=${() => void this._handleOpenStoreSettings(store, "checkout")}
                >
                  <uui-icon name="icon-brush"></uui-icon>
                  Customize Checkout
                </uui-button>
              `
            : nothing}
          <uui-button
            compact
            look="outline"
            label="Close store panel"
            @click=${() => {
              this._selectedStore = null;
            }}
          >
            Close
          </uui-button>
        </div>

        <uui-tab-group class="inspector-tabs">
          <uui-tab
            label="General & Access"
            ?active=${this._activeTab === "general"}
            @click=${() => {
              this._activeTab = "general";
            }}
          >
            General &amp; Access
          </uui-tab>
          <uui-tab
            label="Domains & Routing"
            ?active=${this._activeTab === "domains"}
            @click=${() => {
              this._activeTab = "domains";
            }}
          >
            Domains &amp; Routing (${this._editDomains.length})
          </uui-tab>
          <uui-tab
            label="Catalog & Warehouses"
            ?active=${this._activeTab === "catalog"}
            @click=${() => {
              this._activeTab = "catalog";
            }}
          >
            Catalog &amp; Warehouses
          </uui-tab>
          <uui-tab
            label="Provider Overrides"
            ?active=${this._activeTab === "providers"}
            @click=${() => {
              this._activeTab = "providers";
            }}
          >
            Provider Overrides (${overrideCount}/${store.providerOverrides.length})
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
      { name: "Simple (Single shipping location)", value: "0", selected: this._editStoreMode === 0 },
      { name: "Enterprise (Multi-warehouse & 3PL)", value: "1", selected: this._editStoreMode === 1 },
    ];

    return html`
      <div class="tab-content">
        <umb-property-layout
          label="Display Name"
          description="Friendly label shown in the Backoffice Store Switcher, Orders list, and store selector."
        >
          <div slot="editor">
            <uui-input
              label="Display Name"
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
          label="Store Mode"
          description="Controls whether this store uses simplified single-location Shipping or Enterprise multi-warehouse & 3PL tools."
        >
          <div slot="editor">
            ${this._canWriteSettings
              ? html`
                  <uui-select
                    label="Store Mode"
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
          label="Sort Order"
          description="Display order in the Store Switcher and Stores list."
        >
          <div slot="editor">
            <uui-input
              type="number"
              label="Sort Order"
              .value=${String(this._editSortOrder)}
              ?disabled=${!this._canWriteSettings}
              @input=${(e: Event) => {
                this._editSortOrder = Number((e.target as HTMLInputElement).value) || 0;
              }}
            ></uui-input>
          </div>
        </umb-property-layout>

        <umb-property-layout
          label="Status & Default Store"
          description=${store.isDefault
            ? "The default store is always active and serves as the fallback storefront."
            : "Toggle storefront availability or promote this store to be the default fallback store."}
        >
          <div slot="editor" class="toggle-stack">
            <uui-toggle
              label="Active storefront"
              .checked=${this._editIsActive}
              ?disabled=${!this._canWriteSettings || store.isDefault}
              @change=${(e: Event) => {
                this._editIsActive = (e.target as HTMLInputElement).checked;
              }}
            ></uui-toggle>
            <uui-toggle
              label="Default store"
              .checked=${this._editIsDefault}
              ?disabled=${!this._canWriteSettings || store.isDefault}
              @change=${(e: Event) => {
                this._editIsDefault = (e.target as HTMLInputElement).checked;
              }}
            ></uui-toggle>
          </div>
        </umb-property-layout>

        <umb-property-layout
          label="Allowed User Groups"
          description="Restrict Backoffice access to specific Umbraco user groups. Leave all unchecked to allow all Merchello staff; Administrators always have access."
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
                            ?disabled=${!this._canWriteSettings}
                            @change=${(e: Event) =>
                              this._toggleUserGroup(group.key, (e.target as HTMLInputElement).checked)}
                          ></uui-checkbox>
                          <code class="inline-code">${group.alias}</code>
                        </div>
                      `;
                    })}
                  </div>
                `
              : html`<p class="hint">No Umbraco user groups available.</p>`}
          </div>
        </umb-property-layout>

        ${this._canWriteSettings
          ? html`
              <div class="form-actions form-actions-end">
                <uui-button
                  look="primary"
                  color="positive"
                  label="Save store metadata"
                  .state=${this._isBusy ? "waiting" : undefined}
                  ?disabled=${this._isBusy}
                  @click=${() => void this._handleSaveMetadata()}
                >
                  Save General Settings
                </uui-button>
              </div>
            `
          : nothing}
      </div>
    `;
  }

  private _renderDomainsTab(store: StoreDetailDto) {
    return html`
      <div class="tab-content">
        <p class="hint">
          Bind Umbraco site roots, hostnames, and/or path prefixes (for example <code>shop.example.com</code> + <code>/uk</code>,
          or leave Hostname blank with Path Prefix <code>/uk</code> to match any environment or localhost) to route storefront
          and checkout requests automatically to <strong>${store.displayName}</strong>.
        </p>

        ${this._editDomains.length === 0
          ? html`
              <div class="empty-callout">
                <uui-icon name="icon-globe-alt"></uui-icon>
                <div>
                  <strong>No explicit domain bindings configured</strong>
                  <p>
                    ${store.isDefault
                      ? "Because this is the Default Store, it automatically handles all storefront requests that don't match another store's binding."
                      : "Add a hostname, path prefix (e.g. /uk), or Umbraco site root so visitors can reach this storefront."}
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
                    { name: "None (match by host / path)", value: "", selected: !currentRootKey },
                    ...this._umbracoRoots.map((root) => ({
                      name: `${root.name}${root.url ? ` (${root.url})` : ""}`,
                      value: root.key,
                      selected: root.key.toLowerCase() === currentRootKey.toLowerCase(),
                    })),
                    ...(!hasKnownRoot
                      ? [{ name: `Custom (${currentRootKey})`, value: currentRootKey, selected: true }]
                      : []),
                  ];

                  return html`
                    <div class="domain-card">
                      <div class="domain-card-header">
                        <div class="domain-preview">
                          <uui-icon name="icon-link"></uui-icon>
                          <code>${this._formatRoutePreview(domain.hostname, domain.pathPrefix)}</code>
                          ${domain.isPrimary
                            ? html`<uui-tag color="positive" look="secondary">Primary</uui-tag>`
                            : nothing}
                        </div>
                        <div class="domain-card-controls">
                          <uui-toggle
                            label="Primary"
                            .checked=${domain.isPrimary}
                            ?disabled=${!this._canWriteSettings}
                            @change=${(e: Event) => {
                              const checked = (e.target as HTMLInputElement).checked;
                              this._editDomains = this._editDomains.map((d, idx) => ({
                                ...d,
                                isPrimary: idx === index ? checked : checked ? false : d.isPrimary,
                              }));
                            }}
                          ></uui-toggle>
                          ${this._canWriteSettings
                            ? html`
                                <uui-button
                                  compact
                                  look="outline"
                                  color="danger"
                                  label="Remove domain binding"
                                  @click=${() => {
                                    this._editDomains = this._editDomains.filter((_, idx) => idx !== index);
                                  }}
                                >
                                  Remove
                                </uui-button>
                              `
                            : nothing}
                        </div>
                      </div>

                      <div class="domain-fields-grid">
                        <div class="field">
                          <label>Hostname (optional)</label>
                          <uui-input
                            label="Hostname"
                            placeholder="Any host (or shop.example.com)"
                            .value=${domain.hostname ?? ""}
                            ?disabled=${!this._canWriteSettings}
                            @input=${(e: Event) => {
                              const next = [...this._editDomains];
                              next[index] = { ...next[index], hostname: (e.target as HTMLInputElement).value };
                              this._editDomains = next;
                            }}
                          ></uui-input>
                        </div>
                        <div class="field">
                          <label>Path Prefix</label>
                          <uui-input
                            label="Path Prefix"
                            placeholder="/uk"
                            .value=${domain.pathPrefix ?? ""}
                            ?disabled=${!this._canWriteSettings}
                            @input=${(e: Event) => {
                              const next = [...this._editDomains];
                              next[index] = { ...next[index], pathPrefix: (e.target as HTMLInputElement).value };
                              this._editDomains = next;
                            }}
                          ></uui-input>
                        </div>
                        <div class="field">
                          <label>Culture</label>
                          <uui-input
                            label="Culture"
                            placeholder="en-GB"
                            .value=${domain.culture ?? ""}
                            ?disabled=${!this._canWriteSettings}
                            @input=${(e: Event) => {
                              const next = [...this._editDomains];
                              next[index] = { ...next[index], culture: (e.target as HTMLInputElement).value };
                              this._editDomains = next;
                            }}
                          ></uui-input>
                        </div>
                        <div class="field">
                          <label>Umbraco Site Root</label>
                          ${this._canWriteSettings
                            ? html`
                                <uui-select
                                  label="Umbraco Site Root"
                                  .options=${rootOptions}
                                  @change=${(e: Event) => {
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
                                  ${rootOptions.find((r) => r.selected)?.name ?? "None"}
                                </span>
                              `}
                        </div>
                      </div>
                    </div>
                  `;
                })}
              </div>
            `}

        ${this._canWriteSettings
          ? html`
              <div class="form-actions form-actions-between">
                <uui-button
                  look="secondary"
                  label="Add domain binding"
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
                  Add Domain Binding
                </uui-button>
                <uui-button
                  look="primary"
                  color="positive"
                  label="Save domains"
                  .state=${this._isBusy ? "waiting" : undefined}
                  ?disabled=${this._isBusy}
                  @click=${() => void this._handleSaveDomains()}
                >
                  Save Domains
                </uui-button>
              </div>
            `
          : nothing}
      </div>
    `;
  }

  private _renderCatalogTab() {
    return html`
      <div class="tab-content">
        <umb-property-layout
          label="Warehouse Scope"
          description="Limit which warehouses can fulfill orders for this store. Leave unchecked to allow all active warehouses."
        >
          <div slot="editor" class="scoping-editor">
            <uui-toggle
              label="Restrict warehouses to assigned list"
              .checked=${this._editRestrictWarehouses}
              ?disabled=${!this._canWriteSettings}
              @change=${(e: Event) => {
                this._editRestrictWarehouses = (e.target as HTMLInputElement).checked;
              }}
            ></uui-toggle>

            ${this._warehouses.length > 0
              ? html`
                  <div class="check-card-grid ${!this._editRestrictWarehouses ? "is-dimmed" : ""}">
                    ${this._warehouses.map((warehouse) => {
                      const checked = this._editWarehouseIds.includes(warehouse.id);
                      const label = warehouse.name ?? warehouse.code ?? warehouse.id;
                      return html`
                        <div class="check-card ${checked ? "is-checked" : ""}">
                          <uui-checkbox
                            label=${label}
                            .checked=${checked}
                            ?disabled=${!this._canWriteSettings || !this._editRestrictWarehouses}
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
              : html`<p class="hint">No warehouses configured yet.</p>`}
          </div>
        </umb-property-layout>

        <umb-property-layout
          label="Catalog Scope"
          description="Restrict which products appear and can be purchased in this storefront. Leave unchecked to serve the full shared catalog."
        >
          <div slot="editor" class="scoping-editor">
            <uui-toggle
              label="Restrict catalog to assigned products"
              .checked=${this._editRestrictCatalog}
              ?disabled=${!this._canWriteSettings}
              @change=${(e: Event) => {
                this._editRestrictCatalog = (e.target as HTMLInputElement).checked;
              }}
            ></uui-toggle>

            <div class="catalog-products-header">
              <span class="field-label">Assigned Products (${this._editProductRootIds.length})</span>
              ${this._canWriteSettings
                ? html`
                    <div class="row-actions">
                      ${this._editProductRootIds.length > 0
                        ? html`
                            <uui-button
                              compact
                              look="outline"
                              color="danger"
                              label="Clear all assigned products"
                              ?disabled=${!this._editRestrictCatalog || this._isBusy}
                              @click=${() => {
                                this._editProductRootIds = [];
                              }}
                            >
                              Clear All
                            </uui-button>
                          `
                        : nothing}
                      <uui-button
                        compact
                        look="secondary"
                        label="Select products"
                        ?disabled=${!this._editRestrictCatalog || this._isBusy}
                        @click=${() => void this._handlePickCatalogProducts()}
                      >
                        Select Products
                      </uui-button>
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
                        ? "No products assigned yet. Click Select Products above (or manage store availability on any product)."
                        : "Catalog restriction is off — this store serves the full shared catalog."}
                    </span>
                  </div>
                `
              : html`
                  <div class="assigned-product-list ${!this._editRestrictCatalog ? "is-dimmed" : ""}">
                    ${this._editProductRootIds.map((rootId) => {
                      const info = this._productInfoByRootId[rootId.toLowerCase()];
                      const displayName = info?.name ?? "Product";
                      const metaParts = [info?.sku, info?.productTypeName].filter(Boolean);
                      return html`
                        <div class="assigned-product-row">
                          <div class="assigned-product-info">
                            <strong>${displayName}</strong>
                            ${metaParts.length > 0
                              ? html`<span class="sub-code">${metaParts.join(" · ")}</span>`
                              : nothing}
                          </div>
                          ${this._canWriteSettings
                            ? html`
                                <uui-button
                                  compact
                                  look="outline"
                                  color="danger"
                                  label="Remove ${displayName}"
                                  ?disabled=${!this._editRestrictCatalog || this._isBusy}
                                  @click=${() => this._removeCatalogProduct(rootId)}
                                >
                                  Remove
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

        ${this._canWriteSettings
          ? html`
              <div class="form-actions form-actions-end">
                <uui-button
                  look="primary"
                  color="positive"
                  label="Save catalog and warehouse scoping"
                  .state=${this._isBusy ? "waiting" : undefined}
                  ?disabled=${this._isBusy}
                  @click=${() => void this._handleSaveCatalogAndWarehouses()}
                >
                  Save Catalog &amp; Warehouses
                </uui-button>
              </div>
            `
          : nothing}
      </div>
    `;
  }

  private _renderProvidersTab(store: StoreDetailDto) {
    return html`
      <div class="tab-content">
        <div class="providers-banner">
          <div class="providers-banner-text">
            <strong>Global inheritance with store-level overrides</strong>
            <p>
              Providers inherit Global credentials by default. Open <strong>Providers</strong> while switched into
              <strong>${store.displayName}</strong> to create a store-specific override, or revert overrides back to Global below.
            </p>
          </div>
          ${store.isActive
            ? html`
                <uui-button
                  look="secondary"
                  label="Configure providers for ${store.displayName}"
                  @click=${() => void this._handleOpenStoreProviders(store)}
                >
                  Configure Providers
                </uui-button>
              `
            : nothing}
        </div>

        ${store.providerOverrides.length === 0
          ? html`<p class="hint">No providers configured yet.</p>`
          : html`
              <uui-table>
                <uui-table-head>
                  <uui-table-head-cell>Type</uui-table-head-cell>
                  <uui-table-head-cell>Provider</uui-table-head-cell>
                  <uui-table-head-cell>Source</uui-table-head-cell>
                  <uui-table-head-cell>Store Webhook URL</uui-table-head-cell>
                  <uui-table-head-cell>Actions</uui-table-head-cell>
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
                          ${item.hasStoreOverride ? "Store Override" : "Inherits Global"}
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
                                  label="Copy webhook URL"
                                  @click=${() => void this._handleCopyWebhookUrl(item.storeWebhookPath!)}
                                >
                                  Copy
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
                                label="Revert to Global"
                                ?disabled=${this._isBusy}
                                @click=${() =>
                                  void this._handleRevertProviderOverride(
                                    item.providerType,
                                    item.providerKey,
                                  )}
                              >
                                Revert to Global
                              </uui-button>
                            `
                          : html`<span class="muted">—</span>`}
                      </uui-table-cell>
                    </uui-table-row>
                  `,
                )}
              </uui-table>
            `}
      </div>
    `;
  }

  static override readonly styles = css`
    :host {
      display: block;
      padding: var(--uui-size-layout-1, 20px);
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
  `;
}

export default MerchelloStoresListElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-stores-list": MerchelloStoresListElement;
  }
}
