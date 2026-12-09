import { LitElement, html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import { UMB_CONFIRM_MODAL, UMB_MODAL_MANAGER_CONTEXT } from "@umbraco-cms/backoffice/modal";
import type { UmbModalManagerContext } from "@umbraco-cms/backoffice/modal";
import { MerchelloApi } from "@api/merchello-api.js";
import type { WarehouseListDto } from "@warehouses/types/warehouses.types.js";
import type {
  StoreDetailDto,
  StoreDomainInputDto,
  StoreSummaryDto,
  StoreUmbracoRootOptionDto,
  StoreUserGroupOptionDto,
} from "@stores/types/store.types.js";
import { formatStoreModeLabel, toNumericStoreMode } from "@stores/types/store.types.js";
import { refreshAccessibleStores, setActiveStore } from "@stores/services/active-store.store.js";
import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import { MerchelloPermissionsController } from "@permissions/controllers/permissions.controller.js";
import { MERCHELLO_PRODUCT_PICKER_MODAL } from "@shared/product-picker/product-picker-modal.token.js";

type DetailTab = "general" | "domains" | "catalog" | "providers";

@customElement("merchello-stores-list")
export class MerchelloStoresListElement extends UmbElementMixin(LitElement) {
  @state() private _stores: StoreSummaryDto[] = [];
  @state() private _warehouses: WarehouseListDto[] = [];
  @state() private _userGroups: StoreUserGroupOptionDto[] = [];
  @state() private _umbracoRoots: StoreUmbracoRootOptionDto[] = [];
  @state() private _productNameByRootId: Record<string, string> = {};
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

  private async _loadInitial(): Promise<void> {
    this._isLoading = true;
    const [storesResult, warehousesResult, optionsResult, productsResult] = await Promise.all([
      MerchelloApi.getStores(true),
      MerchelloApi.getWarehousesList(),
      MerchelloApi.getStoreManagementOptions(),
      MerchelloApi.getProducts({ page: 1, pageSize: 200, ignoreStoreCatalogFilter: true }),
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

    const nameMap: Record<string, string> = { ...this._productNameByRootId };
    for (const item of productsResult.data?.items ?? []) {
      if (item.productRootId && item.rootName) {
        nameMap[item.productRootId.toLowerCase()] = item.rootName;
      }
    }
    this._productNameByRootId = nameMap;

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
  }

  private _resetCreateForm(): void {
    this._createName = "";
    this._createKey = "";
    this._createKeyManuallyEdited = false;
    this._createCurrency = "USD";
    this._createCountry = "US";
    this._createMode = 0;
    this._createCloneFromId = "";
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
      const nextNames: Record<string, string> = { ...this._productNameByRootId };

      for (const sel of selections) {
        const rootId = sel.productRootId || sel.productId;
        if (!rootId) continue;
        const lower = rootId.toLowerCase();
        if (sel.name) {
          nextNames[lower] = sel.name;
        }
        if (!existingLower.has(lower)) {
          existingLower.add(lower);
          addedIds.push(rootId);
        }
      }

      this._productNameByRootId = nextNames;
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
    await this._selectStore(this._selectedStore.id);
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

  override render() {
    return html`
      <div class="stores-layout">
        <uui-box headline="Stores">
          <div slot="header-actions" class="header-actions">
            ${this._canWriteSettings
              ? html`
                  <uui-button
                    look="primary"
                    color="positive"
                    label="Create store"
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
            Manage multi-storefronts, domain bindings, catalog and warehouse assignments, and store-specific provider overrides.
            Single-store installations remain uncluttered until a second store is created.
          </p>

          ${this._showCreateForm ? this._renderCreateForm() : nothing}

          ${this._isLoading
            ? html`<div class="loading-row"><uui-loader-circle></uui-loader-circle> Loading stores...</div>`
            : html`
                <uui-table>
                  <uui-table-head>
                    <uui-table-head-cell>Store</uui-table-head-cell>
                    <uui-table-head-cell>Key</uui-table-head-cell>
                    <uui-table-head-cell>Currency</uui-table-head-cell>
                    <uui-table-head-cell>Mode</uui-table-head-cell>
                    <uui-table-head-cell>Domains</uui-table-head-cell>
                    <uui-table-head-cell>Status</uui-table-head-cell>
                    <uui-table-head-cell>Actions</uui-table-head-cell>
                  </uui-table-head>
                  ${this._stores.map(
                    (store) => html`
                      <uui-table-row
                        class=${this._selectedStore?.id === store.id ? "selected-row" : ""}
                      >
                        <uui-table-cell>
                          <strong>${store.displayName}</strong>
                          ${store.isDefault
                            ? html`<uui-tag color="positive" look="primary" class="badge">Default</uui-tag>`
                            : nothing}
                        </uui-table-cell>
                        <uui-table-cell><code>${store.storeKey}</code></uui-table-cell>
                        <uui-table-cell>${store.storeCurrencyCode} (${store.storeCurrencySymbol})</uui-table-cell>
                        <uui-table-cell>${formatStoreModeLabel(store.storeMode)}</uui-table-cell>
                        <uui-table-cell>${store.domainCount}</uui-table-cell>
                        <uui-table-cell>
                          <uui-tag color=${store.isActive ? "positive" : "default"} look="secondary">
                            ${store.isActive ? "Active" : "Archived"}
                          </uui-tag>
                        </uui-table-cell>
                        <uui-table-cell>
                          <div class="row-actions">
                            <uui-button
                              compact
                              look="secondary"
                              label="Manage ${store.displayName}"
                              @click=${() => void this._selectStore(store.id)}
                            >
                              Manage
                            </uui-button>
                            ${store.isActive && this._stores.filter((s) => s.isActive).length > 1
                              ? html`
                                  <uui-button
                                    compact
                                    look="outline"
                                    label="Switch to ${store.displayName}"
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
                          </div>
                        </uui-table-cell>
                      </uui-table-row>
                    `,
                  )}
                </uui-table>
              `}
        </uui-box>

        ${this._selectedStore ? this._renderSelectedStoreDetail(this._selectedStore) : nothing}
      </div>
    `;
  }

  private _renderCreateForm() {
    return html`
      <div class="create-panel">
        <h4>Create New Store</h4>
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
            <label>Store Key (URL / Webhook slug) *</label>
            <uui-input
              label="Store Key"
              placeholder="uk-flagship"
              .value=${this._createKey}
              @input=${(e: Event) => {
                const value = (e.target as HTMLInputElement).value;
                this._createKey = value;
                this._createKeyManuallyEdited = value.trim().length > 0;
              }}
            ></uui-input>
          </div>
          <div class="field">
            <label>Store Currency (ISO 4217)</label>
            <uui-input
              label="Currency"
              placeholder="GBP"
              maxlength="3"
              .value=${this._createCurrency}
              @input=${(e: Event) => {
                this._createCurrency = (e.target as HTMLInputElement).value;
              }}
            ></uui-input>
          </div>
          <div class="field">
            <label>Default Country (ISO-2)</label>
            <uui-input
              label="Country"
              placeholder="GB"
              maxlength="2"
              .value=${this._createCountry}
              @input=${(e: Event) => {
                this._createCountry = (e.target as HTMLInputElement).value;
              }}
            ></uui-input>
          </div>
          <div class="field">
            <label>Store Mode</label>
            <select
              class="native-select"
              .value=${String(this._createMode)}
              @change=${(e: Event) => {
                this._createMode = Number((e.target as HTMLSelectElement).value) === 1 ? 1 : 0;
              }}
            >
              <option value="0">Simple (Single shipping location)</option>
              <option value="1">Enterprise (Multi-warehouse & 3PL)</option>
            </select>
          </div>
          <div class="field">
            <label>Clone Settings From (optional — excludes orders, customers & secrets)</label>
            <select
              class="native-select"
              .value=${this._createCloneFromId}
              @change=${(e: Event) => {
                this._createCloneFromId = (e.target as HTMLSelectElement).value;
              }}
            >
              <option value="">Start fresh</option>
              ${this._stores.map(
                (store) => html`<option value=${store.id}>${store.displayName} (${store.storeKey})</option>`,
              )}
            </select>
          </div>
          <div class="field">
            <label>Initial Hostname (optional)</label>
            <uui-input
              label="Hostname"
              placeholder="shop.example.co.uk"
              .value=${this._createHostname}
              @input=${(e: Event) => {
                this._createHostname = (e.target as HTMLInputElement).value;
              }}
            ></uui-input>
          </div>
          <div class="field">
            <label>Initial Path Prefix (optional)</label>
            <uui-input
              label="Path Prefix"
              placeholder="/uk"
              .value=${this._createPathPrefix}
              @input=${(e: Event) => {
                this._createPathPrefix = (e.target as HTMLInputElement).value;
              }}
            ></uui-input>
          </div>
        </div>
        <div class="form-actions">
          <uui-button
            look="primary"
            color="positive"
            label="Save new store"
            ?disabled=${this._isBusy}
            @click=${() => void this._handleCreateStore()}
          >
            Create Store
          </uui-button>
        </div>
      </div>
    `;
  }

  private _renderSelectedStoreDetail(store: StoreDetailDto) {
    return html`
      <uui-box headline="${store.displayName} (${store.storeKey})">
        <div class="tabs">
          <uui-button
            look=${this._activeTab === "general" ? "primary" : "secondary"}
            compact
            label="General & Access"
            @click=${() => {
              this._activeTab = "general";
            }}
          >
            General & Access
          </uui-button>
          <uui-button
            look=${this._activeTab === "domains" ? "primary" : "secondary"}
            compact
            label="Domains & Routing"
            @click=${() => {
              this._activeTab = "domains";
            }}
          >
            Domains (${this._editDomains.length})
          </uui-button>
          <uui-button
            look=${this._activeTab === "catalog" ? "primary" : "secondary"}
            compact
            label="Catalog & Warehouses"
            @click=${() => {
              this._activeTab = "catalog";
            }}
          >
            Catalog & Warehouses
          </uui-button>
          <uui-button
            look=${this._activeTab === "providers" ? "primary" : "secondary"}
            compact
            label="Provider Overrides"
            @click=${() => {
              this._activeTab = "providers";
            }}
          >
            Provider Overrides (${store.providerOverrides.length})
          </uui-button>
        </div>

        ${this._activeTab === "general" ? this._renderGeneralTab(store) : nothing}
        ${this._activeTab === "domains" ? this._renderDomainsTab() : nothing}
        ${this._activeTab === "catalog" ? this._renderCatalogTab() : nothing}
        ${this._activeTab === "providers" ? this._renderProvidersTab(store) : nothing}
      </uui-box>
    `;
  }

  private _renderGeneralTab(store: StoreDetailDto) {
    return html`
      <div class="tab-content">
        <div class="form-grid">
          <div class="field">
            <label>Display Name</label>
            <uui-input
              label="Display Name"
              .value=${this._editDisplayName}
              ?disabled=${!this._canWriteSettings}
              @input=${(e: Event) => {
                this._editDisplayName = (e.target as HTMLInputElement).value;
              }}
            ></uui-input>
          </div>
          <div class="field">
            <label>Store Mode</label>
            <select
              class="native-select"
              .value=${String(this._editStoreMode)}
              ?disabled=${!this._canWriteSettings}
              @change=${(e: Event) => {
                this._editStoreMode = Number((e.target as HTMLSelectElement).value) === 1 ? 1 : 0;
              }}
            >
              <option value="0">Simple</option>
              <option value="1">Enterprise</option>
            </select>
          </div>
          <div class="field">
            <label>Sort Order</label>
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
          <div class="field toggles">
            <uui-toggle
              label="Active"
              .checked=${this._editIsActive}
              ?disabled=${!this._canWriteSettings || store.isDefault}
              @change=${(e: Event) => {
                this._editIsActive = (e.target as HTMLInputElement).checked;
              }}
            ></uui-toggle>
            <uui-toggle
              label="Default Store"
              .checked=${this._editIsDefault}
              ?disabled=${!this._canWriteSettings || store.isDefault}
              @change=${(e: Event) => {
                this._editIsDefault = (e.target as HTMLInputElement).checked;
              }}
            ></uui-toggle>
          </div>
        </div>

        <div class="field full-width">
          <label>Allowed Umbraco User Groups (leave all unchecked to allow all Merchello staff; Administrators always have access)</label>
          ${this._userGroups.length > 0
            ? html`
                <div class="warehouse-checks">
                  ${this._userGroups.map((group) => {
                    const checked = this._editAllowedGroupKeys.some(
                      (k) => k.toLowerCase() === group.key.toLowerCase(),
                    );
                    return html`
                      <label class="check-item">
                        <input
                          type="checkbox"
                          .checked=${checked}
                          ?disabled=${!this._canWriteSettings}
                          @change=${(e: Event) =>
                            this._toggleUserGroup(group.key, (e.target as HTMLInputElement).checked)}
                        />
                        <span>${group.name} <code class="inline-code">${group.alias}</code></span>
                      </label>
                    `;
                  })}
                </div>
              `
            : html`<p class="hint">No Umbraco user groups returned.</p>`}
        </div>

        ${this._canWriteSettings
          ? html`
              <div class="form-actions">
                <uui-button
                  look="primary"
                  color="positive"
                  label="Save store metadata"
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

  private _renderDomainsTab() {
    return html`
      <div class="tab-content">
        <p class="hint">
          Bind Umbraco site roots, hostnames, and/or path prefixes (e.g. <code>shop.example.com</code> + <code>/uk</code>,
          or leave Hostname blank with Path Prefix <code>/uk</code> to match any environment/localhost) to resolve this store
          automatically on storefront requests.
        </p>

        ${this._editDomains.length > 0
          ? html`
              <div class="domain-row domain-header" aria-hidden="true">
                <span>Hostname (optional)</span>
                <span>Path Prefix</span>
                <span>Culture</span>
                <span>Umbraco Site Root</span>
                <span>Primary</span>
                <span></span>
              </div>
            `
          : nothing}

        ${this._editDomains.map(
          (domain, index) => {
            const currentRootKey = (domain.umbracoRootKey ?? "").trim();
            const hasKnownRoot =
              !currentRootKey ||
              this._umbracoRoots.some((r) => r.key.toLowerCase() === currentRootKey.toLowerCase());
            return html`
            <div class="domain-row">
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
              <select
                class="native-select"
                aria-label="Umbraco Site Root"
                .value=${currentRootKey}
                ?disabled=${!this._canWriteSettings}
                @change=${(e: Event) => {
                  const next = [...this._editDomains];
                  next[index] = {
                    ...next[index],
                    umbracoRootKey: (e.target as HTMLSelectElement).value || null,
                  };
                  this._editDomains = next;
                }}
              >
                <option value="">None (match by host/path)</option>
                ${this._umbracoRoots.map(
                  (root) => html`
                    <option
                      value=${root.key}
                      ?selected=${root.key.toLowerCase() === currentRootKey.toLowerCase()}
                    >
                      ${root.name}${root.url ? ` (${root.url})` : ""}
                    </option>
                  `,
                )}
                ${!hasKnownRoot
                  ? html`<option value=${currentRootKey} selected>Custom (${currentRootKey})</option>`
                  : nothing}
              </select>
              <uui-toggle
                label="Primary"
                .checked=${domain.isPrimary}
                ?disabled=${!this._canWriteSettings}
                @change=${(e: Event) => {
                  const checked = (e.target as HTMLInputElement).checked;
                  this._editDomains = this._editDomains.map((d, idx) => ({
                    ...d,
                    isPrimary: idx === index ? checked : (checked ? false : d.isPrimary),
                  }));
                }}
              ></uui-toggle>
              ${this._canWriteSettings
                ? html`
                    <uui-button
                      compact
                      look="outline"
                      color="danger"
                      label="Remove domain"
                      @click=${() => {
                        this._editDomains = this._editDomains.filter((_, idx) => idx !== index);
                      }}
                    >
                      Remove
                    </uui-button>
                  `
                : nothing}
            </div>
          `;
          },
        )}

        ${this._canWriteSettings
          ? html`
              <div class="form-actions">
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
        <div class="scoping-block">
          <uui-toggle
            label="Restrict warehouses to assigned list (unchecked = all warehouses available)"
            .checked=${this._editRestrictWarehouses}
            ?disabled=${!this._canWriteSettings}
            @change=${(e: Event) => {
              this._editRestrictWarehouses = (e.target as HTMLInputElement).checked;
            }}
          ></uui-toggle>

          ${this._warehouses.length > 0
            ? html`
                <div class="warehouse-checks">
                  ${this._warehouses.map((warehouse) => {
                    const checked = this._editWarehouseIds.includes(warehouse.id);
                    return html`
                      <label class="check-item">
                        <input
                          type="checkbox"
                          .checked=${checked}
                          ?disabled=${!this._canWriteSettings || !this._editRestrictWarehouses}
                          @change=${(e: Event) => {
                            const nextChecked = (e.target as HTMLInputElement).checked;
                            this._editWarehouseIds = nextChecked
                              ? [...new Set([...this._editWarehouseIds, warehouse.id])]
                              : this._editWarehouseIds.filter((id) => id !== warehouse.id);
                          }}
                        />
                        <span>${warehouse.name ?? warehouse.code ?? warehouse.id}</span>
                      </label>
                    `;
                  })}
                </div>
              `
            : nothing}
        </div>

        <div class="scoping-block">
          <uui-toggle
            label="Restrict catalog to assigned products (unchecked = full shared catalog)"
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
                  <uui-button
                    compact
                    look="secondary"
                    label="Select products"
                    ?disabled=${!this._editRestrictCatalog || this._isBusy}
                    @click=${() => void this._handlePickCatalogProducts()}
                  >
                    Select Products
                  </uui-button>
                `
              : nothing}
          </div>

          ${this._editProductRootIds.length === 0
            ? html`
                <p class="hint">
                  ${this._editRestrictCatalog
                    ? "No products assigned yet. Click Select Products above (or assign stores from a product's Store Availability panel)."
                    : "Catalog restriction is off — this store serves the full shared catalog."}
                </p>
              `
            : html`
                <div class="assigned-product-list">
                  ${this._editProductRootIds.map((rootId) => {
                    const displayName = this._productNameByRootId[rootId.toLowerCase()];
                    return html`
                      <div class="assigned-product-row">
                        <div class="assigned-product-info">
                          <strong>${displayName ?? "Product"}</strong>
                          <code class="sub-code">${rootId}</code>
                        </div>
                        ${this._canWriteSettings
                          ? html`
                              <uui-button
                                compact
                                look="outline"
                                color="danger"
                                label="Remove product"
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

        ${this._canWriteSettings
          ? html`
              <div class="form-actions">
                <uui-button
                  look="primary"
                  color="positive"
                  label="Save catalog and warehouse scoping"
                  ?disabled=${this._isBusy}
                  @click=${() => void this._handleSaveCatalogAndWarehouses()}
                >
                  Save Catalog & Warehouses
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
        <p class="hint">
          Providers inherit Global credentials by default. Switch into this store from the sidebar switcher and edit a provider
          under <strong>Providers</strong> to create a store-specific override, or revert overrides back to Global below.
          For store-specific payment or fulfilment accounts, configure the store-scoped webhook endpoint in your provider dashboard.
        </p>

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
      gap: var(--uui-size-space-5, 20px);
    }

    .intro,
    .hint {
      margin: 0 0 var(--uui-size-space-4, 16px);
      color: var(--uui-color-text-alt, #6b7280);
      font-size: 0.9rem;
    }

    .loading-row {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-3, 12px);
      padding: var(--uui-size-space-4, 16px) 0;
    }

    .badge {
      margin-left: 8px;
    }

    .row-actions,
    .form-actions,
    .tabs {
      display: flex;
      align-items: center;
      flex-wrap: wrap;
      gap: var(--uui-size-space-2, 8px);
    }

    .webhook-cell {
      display: flex;
      align-items: center;
      flex-wrap: nowrap;
      gap: var(--uui-size-space-2, 8px);
    }

    .webhook-cell code {
      word-break: break-all;
    }

    .webhook-cell uui-button {
      flex-shrink: 0;
    }

    .domain-header {
      font-size: 0.78rem;
      font-weight: 600;
      color: var(--uui-color-text-alt, #6b7280);
      margin-bottom: var(--uui-size-space-2, 6px);
    }

    .inline-code {
      font-size: 0.78rem;
      color: var(--uui-color-text-alt, #6b7280);
    }

    .catalog-products-header {
      display: flex;
      align-items: center;
      justify-content: space-between;
      gap: var(--uui-size-space-3, 12px);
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

    .tabs {
      margin-bottom: var(--uui-size-space-4, 16px);
      padding-bottom: var(--uui-size-space-3, 12px);
      border-bottom: 1px solid var(--uui-color-border, #e9e9eb);
    }

    .create-panel {
      border: 1px solid var(--uui-color-border, #d8d7d9);
      border-radius: var(--uui-border-radius, 4px);
      padding: var(--uui-size-space-4, 16px);
      margin-bottom: var(--uui-size-space-4, 16px);
      background: var(--uui-color-surface-alt, #f9f9fb);
    }

    .create-panel h4 {
      margin: 0 0 var(--uui-size-space-3, 12px);
    }

    .form-grid {
      display: grid;
      grid-template-columns: repeat(auto-fit, minmax(220px, 1fr));
      gap: var(--uui-size-space-4, 16px);
      margin-bottom: var(--uui-size-space-4, 16px);
    }

    .field {
      display: flex;
      flex-direction: column;
      gap: 4px;
    }

    .field label {
      font-size: 0.82rem;
      font-weight: 600;
      color: var(--uui-color-text, #1b264f);
    }

    .field uui-input,
    .native-select,
    .guid-textarea {
      width: 100%;
      box-sizing: border-box;
    }

    .native-select,
    .guid-textarea {
      padding: 6px 10px;
      border: 1px solid var(--uui-color-border, #d8d7d9);
      border-radius: var(--uui-border-radius, 3px);
      background: var(--uui-color-surface, #fff);
      color: var(--uui-color-text, #1b264f);
      font: inherit;
    }

    .toggles {
      justify-content: flex-end;
      gap: 10px;
    }

    .full-width {
      margin-bottom: var(--uui-size-space-4, 16px);
    }

    .domain-row {
      display: grid;
      grid-template-columns: 1.2fr 0.8fr 0.7fr 1.3fr auto auto;
      gap: var(--uui-size-space-2, 8px);
      align-items: center;
      margin-bottom: var(--uui-size-space-3, 10px);
    }

    .scoping-block {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-3, 12px);
      margin-bottom: var(--uui-size-space-5, 20px);
    }

    .warehouse-checks {
      display: flex;
      flex-wrap: wrap;
      gap: var(--uui-size-space-3, 12px);
    }

    .check-item {
      display: inline-flex;
      align-items: center;
      gap: 6px;
      font-size: 0.9rem;
    }

    .sub-code {
      font-size: 0.78rem;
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
