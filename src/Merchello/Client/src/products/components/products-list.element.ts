import { LitElement, html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { UMB_MODAL_MANAGER_CONTEXT, UMB_CONFIRM_MODAL } from "@umbraco-cms/backoffice/modal";
import type { UmbModalManagerContext } from "@umbraco-cms/backoffice/modal";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import type {
  ProductListItemDto,
  ProductListParams,
  ProductTypeDto,
  ProductCollectionDto,
  ProductTagDto,
  ProductColumnKey,
} from "@products/types/product.types.js";
import { MerchelloApi } from "@api/merchello-api.js";
import { getStoreSettings } from "@api/store-settings.js";
import type { PaginationState, PageChangeEventDetail } from "@shared/types/pagination.types.js";
import type { SelectOption } from "@shared/types/index.js";
import { MERCHELLO_CREATE_PRODUCT_MODAL } from "@products/modals/create-product-modal.token.js";
import { MERCHELLO_CLONE_PRODUCT_MODAL } from "@products/modals/product-clone-modal.token.js";
import { MERCHELLO_BULK_EDIT_PRODUCTS_MODAL } from "@products/modals/product-bulk-edit-modal.token.js";
import { navigateToProductDetail } from "@shared/utils/navigation.js";
import "@shared/components/pagination.element.js";
import "@shared/components/merchello-empty-state.element.js";
import "@products/components/product-table.element.js";
import { collectionLayoutStyles } from "@shared/styles/collection-layout.styles.js";
import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import { MerchelloPermissionsController } from "@permissions/controllers/permissions.controller.js";
import { getActiveStoreId, MERCHELLO_STORE_CHANGED_EVENT } from "@stores/services/active-store.store.js";
import "@extensions/components/merchello-extension-slots.element.js";
import { localizeTerm } from "@localization/utils/localize.js";
import type {
  ProductClickEventDetail,
  ProductSelectionChangeEventDetail,
  ProductSortBy,
  ProductSortDir,
  ProductSortChangeEventDetail,
} from "@products/components/product-table.element.js";

@customElement("merchello-products-list")
export class MerchelloProductsListElement extends UmbElementMixin(LitElement) {
  @state() private _products: ProductListItemDto[] = [];
  @state() private _isLoading = true;
  @state() private _isDeleting = false;
  @state() private _errorMessage: string | null = null;
  @state() private _page: number = 1;
  @state() private _pageSize: number = 50;
  @state() private _totalItems: number = 0;
  @state() private _totalPages: number = 0;
  @state() private _selectedProducts: Set<string> = new Set();
  @state() private _searchTerm: string = "";
  @state() private _pendingSearchTerm: string = "";
  @state() private _productTypeId: string = "";
  @state() private _collectionId: string = "";
  @state() private _vendorFilter: string = "";
  @state() private _tagFilter: string = "";
  @state() private _statusFilter: string = "all";
  @state() private _availability: string = "all";
  @state() private _stockStatus: string = "all";
  @state() private _sortBy: ProductSortBy = "name";
  @state() private _sortDir: ProductSortDir = "asc";
  #permissions = new MerchelloPermissionsController(this);
  @state() private _productTypes: ProductTypeDto[] = [];
  @state() private _collections: ProductCollectionDto[] = [];
  @state() private _vendors: string[] = [];
  @state() private _tags: ProductTagDto[] = [];

  private _searchDebounceTimer: ReturnType<typeof setTimeout> | null = null;
  #loadRequestId = 0;
  #modalManager?: UmbModalManagerContext;
  #notificationContext?: UmbNotificationContext;
  #isConnected = false;
  #selectedProductMetadata = new Map<string, ProductListItemDto>();

  private static readonly MAX_BULK_EDIT_PRODUCTS = 200;

  constructor() {
    super();
    this.consumeContext(UMB_MODAL_MANAGER_CONTEXT, (context) => {
      this.#modalManager = context;
    });
    this.consumeContext(UMB_NOTIFICATION_CONTEXT, (context) => {
      this.#notificationContext = context;
    });
  }

  #handleStoreChanged = (): void => {
    this._clearSelection();
    this._productTypeId = "";
    this._collectionId = "";
    this._vendorFilter = "";
    this._tagFilter = "";
    this._page = 1;
    void this._initializeAndLoad();
  };

  private _clearSelection(): void {
    this._selectedProducts = new Set();
    this.#selectedProductMetadata.clear();
  }

  override connectedCallback(): void {
    super.connectedCallback();
    this.#isConnected = true;
    window.addEventListener(MERCHELLO_STORE_CHANGED_EVENT, this.#handleStoreChanged);
    this._readStateFromUrl();
    this._initializeAndLoad();
  }

  private _readStateFromUrl(): void {
    if (typeof window === "undefined") return;
    const params = new URLSearchParams(window.location.search);
    const search = params.get("search") ?? "";
    const type = params.get("type") ?? "";
    const collection = params.get("collection") ?? "";
    const vendor = params.get("vendor") ?? "";
    const tag = params.get("tag") ?? "";
    const status = params.get("status") ?? "all";
    const availability = params.get("availability") ?? "all";
    const stock = params.get("stock") ?? "all";
    const sortBy = params.get("sortBy");
    const sortDir = params.get("sortDir");
    const page = Number.parseInt(params.get("page") ?? "1", 10);

    this._searchTerm = search;
    this._pendingSearchTerm = search;
    this._productTypeId = type;
    this._collectionId = collection;
    this._vendorFilter = vendor;
    this._tagFilter = tag;
    this._statusFilter = ["all", "active", "draft", "archived"].includes(status) ? status : "all";
    this._availability = ["all", "available", "unavailable"].includes(availability) ? availability : "all";
    this._stockStatus = ["all", "in-stock", "low-stock", "out-of-stock"].includes(stock) ? stock : "all";
    this._sortBy =
      sortBy === "price" || sortBy === "datecreated" || sortBy === "dateupdated" || sortBy === "popularity"
        ? sortBy
        : "name";
    this._sortDir =
      this._sortBy === "datecreated" || this._sortBy === "dateupdated" || this._sortBy === "popularity"
        ? "desc"
        : sortDir === "desc"
          ? "desc"
          : "asc";
    this._page = Number.isFinite(page) && page >= 1 ? page : 1;
  }

  private _syncStateToUrl(): void {
    if (typeof window === "undefined") return;
    const params = new URLSearchParams(window.location.search);
    const setOrDelete = (key: string, value: string, defaultValue = ""): void => {
      if (value && value !== defaultValue) {
        params.set(key, value);
      } else {
        params.delete(key);
      }
    };

    setOrDelete("search", this._searchTerm.trim());
    setOrDelete("type", this._productTypeId);
    setOrDelete("collection", this._collectionId);
    setOrDelete("vendor", this._vendorFilter);
    setOrDelete("tag", this._tagFilter);
    setOrDelete("status", this._statusFilter, "all");
    setOrDelete("availability", this._availability, "all");
    setOrDelete("stock", this._stockStatus, "all");
    setOrDelete("sortBy", this._sortBy, "name");
    setOrDelete("sortDir", this._sortDir, "asc");
    setOrDelete("page", String(this._page), "1");

    const queryString = params.toString();
    const nextUrl = `${window.location.pathname}${queryString ? `?${queryString}` : ""}${window.location.hash}`;
    window.history.replaceState(window.history.state, "", nextUrl);
  }

  private async _initializeAndLoad(): Promise<void> {
    const settings = await getStoreSettings();
    if (!this.#isConnected) return;
    this._pageSize = settings.defaultPaginationPageSize;
    this._loadFilterOptions();
    this._loadProducts();
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    this.#isConnected = false;
    window.removeEventListener(MERCHELLO_STORE_CHANGED_EVENT, this.#handleStoreChanged);
    if (this._searchDebounceTimer) {
      clearTimeout(this._searchDebounceTimer);
    }
  }

  private async _loadFilterOptions(): Promise<void> {
    const [typesResult, collectionsResult, vendorsResult, tagsResult] = await Promise.all([
      MerchelloApi.getProductTypes(),
      MerchelloApi.getProductCollections(),
      MerchelloApi.getProductVendors(undefined, 100),
      MerchelloApi.getProductTags(undefined, 100),
    ]);

    if (!this.#isConnected) return;
    if (typesResult.data) this._productTypes = typesResult.data;
    if (collectionsResult.data) this._collections = collectionsResult.data;
    if (vendorsResult.data) this._vendors = vendorsResult.data;
    if (tagsResult.data) this._tags = tagsResult.data;
  }

  private async _loadProducts(): Promise<void> {
    const requestId = ++this.#loadRequestId;
    this._isLoading = true;
    this._errorMessage = null;
    this._syncStateToUrl();

    const params: ProductListParams = {
      page: this._page,
      pageSize: this._pageSize,
      sortBy: this._sortBy,
      sortDir: this._sortDir,
    };

    if (this._searchTerm.trim()) params.search = this._searchTerm.trim();
    if (this._productTypeId) params.productTypeId = this._productTypeId;
    if (this._collectionId) params.collectionId = this._collectionId;
    if (this._vendorFilter) params.vendor = this._vendorFilter;
    if (this._tagFilter) params.tag = this._tagFilter;
    if (this._statusFilter !== "all") params.status = this._statusFilter as ProductListParams["status"];
    if (this._availability !== "all") params.availability = this._availability as ProductListParams["availability"];
    if (this._stockStatus !== "all") params.stockStatus = this._stockStatus as ProductListParams["stockStatus"];

    const { data, error } = await MerchelloApi.getProducts(params);

    if (!this.#isConnected || requestId !== this.#loadRequestId) return;

    if (error) {
      this._errorMessage = error.message;
      this._isLoading = false;
      return;
    }

    if (data) {
      this._products = data.items;
      this._totalItems = data.totalItems;
      this._totalPages = data.totalPages;
      // Preserve cross-page selection and refresh metadata for any selected items visible on this page
      for (const item of data.items) {
        if (this._selectedProducts.has(item.id)) {
          this.#selectedProductMetadata.set(item.id, item);
        }
      }
    }

    this._isLoading = false;
  }

  private _handleSearchInput(e: Event): void {
    const input = e.target as HTMLInputElement;
    this._pendingSearchTerm = input.value;
    if (this._searchDebounceTimer) clearTimeout(this._searchDebounceTimer);
    this._searchDebounceTimer = setTimeout(() => {
      this._searchTerm = this._pendingSearchTerm;
      this._page = 1;
      this._loadProducts();
    }, 300);
  }

  private _handleSearchClear(): void {
    if (this._searchDebounceTimer) {
      clearTimeout(this._searchDebounceTimer);
      this._searchDebounceTimer = null;
    }
    this._pendingSearchTerm = "";
    this._searchTerm = "";
    this._page = 1;
    this._loadProducts();
  }

  private _handleSortChange(e: CustomEvent<ProductSortChangeEventDetail>): void {
    this._sortBy = e.detail.sortBy;
    this._sortDir = e.detail.sortDir;
    this._page = 1;
    this._loadProducts();
  }

  private _handleSortSelectChange(e: Event): void {
    const value = (e.target as HTMLSelectElement).value;
    const [rawBy, rawDir] = value.split(":");
    this._sortBy =
      rawBy === "price" || rawBy === "datecreated" || rawBy === "dateupdated" || rawBy === "popularity"
        ? rawBy
        : "name";
    this._sortDir = rawDir === "desc" ? "desc" : "asc";
    this._page = 1;
    this._loadProducts();
  }

  private _handleStatusFilterChange(e: Event): void {
    this._statusFilter = (e.target as HTMLSelectElement).value;
    this._page = 1;
    this._loadProducts();
  }

  private _handleProductTypeChange(e: Event): void {
    this._productTypeId = (e.target as HTMLSelectElement).value;
    this._page = 1;
    this._loadProducts();
  }

  private _handleCollectionChange(e: Event): void {
    this._collectionId = (e.target as HTMLSelectElement).value;
    this._page = 1;
    this._loadProducts();
  }

  private _handleVendorChange(e: Event): void {
    this._vendorFilter = (e.target as HTMLSelectElement).value;
    this._page = 1;
    this._loadProducts();
  }

  private _handleTagChange(e: Event): void {
    this._tagFilter = (e.target as HTMLSelectElement).value;
    this._page = 1;
    this._loadProducts();
  }

  private _handleAvailabilityChange(e: Event): void {
    this._availability = (e.target as HTMLSelectElement).value;
    this._page = 1;
    this._loadProducts();
  }

  private _handleStockStatusChange(e: Event): void {
    this._stockStatus = (e.target as HTMLSelectElement).value;
    this._page = 1;
    this._loadProducts();
  }

  private _handlePageChange(e: CustomEvent<PageChangeEventDetail>): void {
    this._page = e.detail.page;
    this._loadProducts();
  }

  private _getPaginationState(): PaginationState {
    return {
      page: this._page,
      pageSize: this._pageSize,
      totalItems: this._totalItems,
      totalPages: this._totalPages,
    };
  }

  private _handleSelectionChange(e: CustomEvent<ProductSelectionChangeEventDetail>): void {
    const nextSelected = new Set(e.detail.selectedIds);
    const productsById = new Map(this._products.map((p) => [p.id, p]));

    for (const id of nextSelected) {
      const product = productsById.get(id);
      if (product) {
        this.#selectedProductMetadata.set(id, product);
      }
    }
    for (const cachedId of Array.from(this.#selectedProductMetadata.keys())) {
      if (!nextSelected.has(cachedId)) {
        this.#selectedProductMetadata.delete(cachedId);
      }
    }

    this._selectedProducts = nextSelected;
    this.requestUpdate();
  }

  private _handleProductClick(e: CustomEvent<ProductClickEventDetail>): void {
    const productRootId = e.detail.product.productRootId || e.detail.productId;
    if (!productRootId) return;
    navigateToProductDetail(productRootId);
  }

  private _hasActiveFilters(): boolean {
    return !!(
      this._pendingSearchTerm.trim() ||
      this._searchTerm.trim() ||
      this._productTypeId ||
      this._collectionId ||
      this._vendorFilter ||
      this._tagFilter ||
      this._statusFilter !== "all" ||
      this._availability !== "all" ||
      this._stockStatus !== "all"
    );
  }

  private _handleResetFilters(): void {
    if (this._searchDebounceTimer) {
      clearTimeout(this._searchDebounceTimer);
      this._searchDebounceTimer = null;
    }
    this._pendingSearchTerm = "";
    this._searchTerm = "";
    this._productTypeId = "";
    this._collectionId = "";
    this._vendorFilter = "";
    this._tagFilter = "";
    this._statusFilter = "all";
    this._availability = "all";
    this._stockStatus = "all";
    this._page = 1;
    this._clearSelection();
    this._loadProducts();
  }

  private async _handleDeleteSelected(): Promise<void> {
    const count = this._selectedProducts.size;
    if (count === 0) return;

    const modalContext = this.#modalManager?.open(this, UMB_CONFIRM_MODAL, {
      data: {
        headline: localizeTerm(this, "merchelloProducts_deleteProductsHeadline", "Delete Products"),
        content:
          count === 1
            ? localizeTerm(
                this,
                "merchelloProducts_deleteProductConfirmSingle",
                "Delete 1 product? This action cannot be undone.",
              )
            : localizeTerm(
                this,
                "merchelloProducts_deleteProductsConfirmPlural",
                "Delete %0% products? This action cannot be undone.",
                count,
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
    if (!this.#isConnected) return;

    this._isDeleting = true;

    const selectedIds = Array.from(this._selectedProducts);
    const selectedProductsById = new Map(this._products.map((product) => [product.id, product]));
    const productRootIds = Array.from(
      new Set(
        selectedIds.map(
          (id) =>
            this.#selectedProductMetadata.get(id)?.productRootId ??
            selectedProductsById.get(id)?.productRootId ??
            id,
        ),
      ),
    );

    let successCount = 0;
    let errorCount = 0;

    for (const productRootId of productRootIds) {
      const { error } = await MerchelloApi.deleteProduct(productRootId);
      if (!this.#isConnected) return;
      if (error) {
        errorCount++;
      } else {
        successCount++;
      }
    }

    this._isDeleting = false;

    if (errorCount === count) {
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(this, "merchelloProducts_failedToDeleteProducts", "Failed to delete products"),
          message: localizeTerm(
            this,
            "merchelloProducts_noSelectedProductsDeleted",
            "No selected products could be deleted.",
          ),
        },
      });
      return;
    }

    if (errorCount > 0) {
      this.#notificationContext?.peek("warning", {
        data: {
          headline: localizeTerm(this, "merchelloProducts_partialSuccess", "Partial success"),
          message: localizeTerm(
            this,
            "merchelloProducts_deletedPartialCount",
            "Deleted %0% of %1% selected products.",
            successCount,
            count,
          ),
        },
      });
    } else {
      this.#notificationContext?.peek("positive", {
        data: {
          headline: localizeTerm(this, "merchelloProducts_productsDeleted", "Products deleted"),
          message:
            count === 1
              ? localizeTerm(this, "merchelloProducts_deletedSingleSuccess", "1 product deleted successfully.")
              : localizeTerm(
                  this,
                  "merchelloProducts_deletedPluralSuccess",
                  "%0% products deleted successfully.",
                  count,
                ),
        },
      });
    }

    this._clearSelection();
    await this._loadProducts();
  }

  private async _handleAddProduct(): Promise<void> {
    const modal = this.#modalManager?.open(this, MERCHELLO_CREATE_PRODUCT_MODAL, {
      data: {},
    });

    const result = await modal?.onSubmit().catch(() => undefined);
    if (result?.isCreated && result.productId) {
      navigateToProductDetail(result.productId);
    }
  }

  private _getSelectedProductRootIds(): string[] {
    const selectedById = new Map(this._products.map((p) => [p.id, p]));
    return Array.from(
      new Set(
        Array.from(this._selectedProducts)
          .map(
            (id) =>
              this.#selectedProductMetadata.get(id)?.productRootId ??
              selectedById.get(id)?.productRootId ??
              id,
          )
          .filter((id): id is string => !!id),
      ),
    );
  }

  private async _handleBulkEditSelected(): Promise<void> {
    const productRootIds = this._getSelectedProductRootIds();
    if (productRootIds.length === 0) return;

    if (productRootIds.length > MerchelloProductsListElement.MAX_BULK_EDIT_PRODUCTS) {
      this.#notificationContext?.peek("warning", {
        data: {
          headline: localizeTerm(this, "merchelloProducts_bulkEditLimitHeadline", "Selection exceeds bulk edit limit"),
          message: localizeTerm(
            this,
            "merchelloProducts_bulkEditLimitMessage",
            "Bulk edit supports up to %0% products at once. You currently have %1% selected.",
            MerchelloProductsListElement.MAX_BULK_EDIT_PRODUCTS,
            productRootIds.length,
          ),
        },
      });
      return;
    }

    const modal = this.#modalManager?.open(this, MERCHELLO_BULK_EDIT_PRODUCTS_MODAL, {
      data: { productRootIds },
    });

    const value = await modal?.onSubmit().catch(() => undefined);
    if (!this.#isConnected || !value?.isSaved || !value.result) return;

    const summary = value.result;
    const hasWarnings = summary.errors.length > 0 || summary.skippedCount > 0;
    this.#notificationContext?.peek(hasWarnings ? "warning" : "positive", {
      data: {
        headline: localizeTerm(this, "merchelloProducts_bulkEditCompleteHeadline", "Bulk edit complete"),
        message: hasWarnings
          ? localizeTerm(
              this,
              "merchelloProducts_bulkEditCompleteWithSkippedMessage",
              "Updated %0% product(s) (%1% variant(s)). Skipped %2% product(s).",
              summary.processedRootCount,
              summary.updatedVariantCount,
              summary.skippedCount,
            )
          : localizeTerm(
              this,
              "merchelloProducts_bulkEditCompleteMessage",
              "Updated %0% product(s) (%1% variant(s)).",
              summary.processedRootCount,
              summary.updatedVariantCount,
            ),
      },
    });

    if (summary.removedScheduleDateCount > 0) {
      this.#notificationContext?.peek("warning", {
        data: {
          headline: localizeTerm(this, "merchelloProducts_publishingLifecycleHeadline", "Publishing Lifecycle & Schedule"),
          message: localizeTerm(
            this,
            "merchelloProducts_pastScheduleDatesRemoved",
            "Schedule dates that had already passed were removed. Set a new date to schedule again.",
          ),
        },
      });
    }

    this._clearSelection();
    await Promise.all([this._loadFilterOptions(), this._loadProducts()]);
  }

  private async _handleCloneSelected(): Promise<void> {
    if (this._selectedProducts.size !== 1) return;
    const selectedId = Array.from(this._selectedProducts)[0];
    const selectedProduct =
      this.#selectedProductMetadata.get(selectedId) ??
      this._products.find((p) => p.id === selectedId);
    if (!selectedProduct) return;

    const modal = this.#modalManager?.open(this, MERCHELLO_CLONE_PRODUCT_MODAL, {
      data: {
        productRootId: selectedProduct.productRootId || selectedProduct.id,
        productName: selectedProduct.rootName,
        isDigitalProduct: selectedProduct.isDigitalProduct,
      },
    });

    const value = await modal?.onSubmit().catch(() => undefined);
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

    navigateToProductDetail(value.clonedProductId);
  }

  private _tableColumns: ProductColumnKey[] = ["select", "rootName", "productType", "sku", "price", "status", "purchaseable", "variants"];

  private _getStatusFilterOptions(): SelectOption[] {
    return [
      {
        name: localizeTerm(this, "merchelloProducts_allStatuses", "All Statuses"),
        value: "all",
        selected: this._statusFilter === "all",
      },
      {
        name: localizeTerm(this, "merchelloStatus_active", "Active"),
        value: "active",
        selected: this._statusFilter === "active",
      },
      {
        name: localizeTerm(this, "merchelloStatus_draft", "Draft"),
        value: "draft",
        selected: this._statusFilter === "draft",
      },
      {
        name: localizeTerm(this, "merchelloStatus_archived", "Archived"),
        value: "archived",
        selected: this._statusFilter === "archived",
      },
    ];
  }

  private _getSortOptions(): SelectOption[] {
    const currentKey =
      this._sortBy === "datecreated" || this._sortBy === "dateupdated" || this._sortBy === "popularity"
        ? `${this._sortBy}:desc`
        : `${this._sortBy}:${this._sortDir}`;
    return [
      {
        name: localizeTerm(this, "merchelloProducts_sortNameAsc", "Name (A–Z)"),
        value: "name:asc",
        selected: currentKey === "name:asc",
      },
      {
        name: localizeTerm(this, "merchelloProducts_sortNameDesc", "Name (Z–A)"),
        value: "name:desc",
        selected: currentKey === "name:desc",
      },
      {
        name: localizeTerm(this, "merchelloProducts_sortPriceAsc", "Price (Low–High)"),
        value: "price:asc",
        selected: currentKey === "price:asc",
      },
      {
        name: localizeTerm(this, "merchelloProducts_sortPriceDesc", "Price (High–Low)"),
        value: "price:desc",
        selected: currentKey === "price:desc",
      },
      {
        name: localizeTerm(this, "merchelloProducts_sortNewest", "Newest"),
        value: "datecreated:desc",
        selected: currentKey === "datecreated:desc",
      },
      {
        name: localizeTerm(this, "merchelloProducts_sortRecentlyUpdated", "Recently Updated"),
        value: "dateupdated:desc",
        selected: currentKey === "dateupdated:desc",
      },
      {
        name: localizeTerm(this, "merchelloProducts_sortPopularity", "Most Popular"),
        value: "popularity:desc",
        selected: currentKey === "popularity:desc",
      },
    ];
  }

  private _getProductTypeOptions(): SelectOption[] {
    return [
      { name: localizeTerm(this, "merchelloProducts_allTypes", "All Types"), value: "", selected: this._productTypeId === "" },
      ...this._productTypes.map((t) => ({ name: t.name, value: t.id, selected: this._productTypeId === t.id })),
    ];
  }

  private _getCollectionOptions(): SelectOption[] {
    return [
      {
        name: localizeTerm(this, "merchelloProducts_allCollections", "All Collections"),
        value: "",
        selected: this._collectionId === "",
      },
      ...this._collections.map((c) => ({ name: c.name, value: c.id, selected: this._collectionId === c.id })),
    ];
  }

  private _getVendorOptions(): SelectOption[] {
    const hasActiveVendor =
      this._vendorFilter !== "" &&
      this._vendors.some((v) => v.toLowerCase() === this._vendorFilter.toLowerCase());
    const extraVendor: SelectOption[] =
      this._vendorFilter && !hasActiveVendor
        ? [{ name: this._vendorFilter, value: this._vendorFilter, selected: true }]
        : [];
    return [
      {
        name: localizeTerm(this, "merchelloProducts_allVendors", "All Vendors"),
        value: "",
        selected: this._vendorFilter === "",
      },
      ...extraVendor,
      ...this._vendors.map((v) => ({
        name: v,
        value: v,
        selected: this._vendorFilter.toLowerCase() === v.toLowerCase(),
      })),
    ];
  }

  private _getTagOptions(): SelectOption[] {
    const hasActiveTag =
      this._tagFilter !== "" &&
      this._tags.some((t) => t.name.toLowerCase() === this._tagFilter.toLowerCase());
    const extraTag: SelectOption[] =
      this._tagFilter && !hasActiveTag
        ? [{ name: this._tagFilter, value: this._tagFilter, selected: true }]
        : [];
    return [
      {
        name: localizeTerm(this, "merchelloProducts_allTags", "All Tags"),
        value: "",
        selected: this._tagFilter === "",
      },
      ...extraTag,
      ...this._tags.map((t) => ({
        name: `${t.name} (${t.productCount})`,
        value: t.name,
        selected: this._tagFilter.toLowerCase() === t.name.toLowerCase(),
      })),
    ];
  }

  private _getAvailabilityOptions(): SelectOption[] {
    return [
      {
        name: localizeTerm(this, "merchelloProducts_allAvailability", "All Availability"),
        value: "all",
        selected: this._availability === "all",
      },
      {
        name: localizeTerm(this, "merchelloProducts_available", "Available"),
        value: "available",
        selected: this._availability === "available",
      },
      {
        name: localizeTerm(this, "merchelloProducts_unavailable", "Unavailable"),
        value: "unavailable",
        selected: this._availability === "unavailable",
      },
    ];
  }

  private _getStockStatusOptions(): SelectOption[] {
    return [
      {
        name: localizeTerm(this, "merchelloProducts_allStock", "All Stock"),
        value: "all",
        selected: this._stockStatus === "all",
      },
      {
        name: localizeTerm(this, "merchelloStatus_inStock", "In Stock"),
        value: "in-stock",
        selected: this._stockStatus === "in-stock",
      },
      {
        name: localizeTerm(this, "merchelloStatus_lowStock", "Low Stock"),
        value: "low-stock",
        selected: this._stockStatus === "low-stock",
      },
      {
        name: localizeTerm(this, "merchelloStatus_outOfStock", "Out of Stock"),
        value: "out-of-stock",
        selected: this._stockStatus === "out-of-stock",
      },
    ];
  }

  private _renderLoadingState(): unknown {
    return html`<div class="loading"><uui-loader></uui-loader></div>`;
  }

  private _renderErrorState(): unknown {
    return html`
      <div class="error-banner" role="alert">
        <uui-icon name="icon-alert"></uui-icon>
        <span>${this._errorMessage}</span>
        <uui-button
          look="secondary"
          label=${localizeTerm(this, "merchelloProducts_retryLoadingProducts", "Retry loading products")}
          @click=${() => this._loadProducts()}>
          ${localizeTerm(this, "merchelloCommon_retry", "Retry")}
        </uui-button>
      </div>
    `;
  }

  private _renderEmptyState(): unknown {
    const hasFilters = this._hasActiveFilters();

    return html`
      <merchello-empty-state
        icon="icon-box"
        headline=${hasFilters
          ? localizeTerm(this, "merchelloProducts_noMatchingProducts", "No matching products")
          : localizeTerm(this, "merchelloCommon_noProductsFound", "No products found")}
        message=${hasFilters
          ? localizeTerm(this, "merchelloProducts_noMatchingProductsMessage", "Try adjusting your filters to see more results.")
          : localizeTerm(
              this,
              "merchelloProducts_emptyCatalogueMessage",
              "Products will appear here once you add them to your catalogue.",
            )}>
        ${hasFilters
          ? html`
              <uui-button
                slot="actions"
                look="secondary"
                label=${localizeTerm(this, "merchelloProducts_resetFilters", "Reset filters")}
                @click=${this._handleResetFilters}>
                ${localizeTerm(this, "merchelloProducts_resetFilters", "Reset filters")}
              </uui-button>
            `
          : ""}
      </merchello-empty-state>
    `;
  }

  private _renderProductsTable(): unknown {
    const canSelectRows =
      this.#permissions.has(MERCHELLO_PERMISSIONS.catalogWrite) ||
      this.#permissions.has(MERCHELLO_PERMISSIONS.catalogDelete);
    const columns = canSelectRows
      ? this._tableColumns
      : this._tableColumns.filter((column) => column !== "select");

    return html`
      <merchello-product-table
        .products=${this._products}
        .columns=${columns}
        .selectable=${canSelectRows}
        .selectedIds=${canSelectRows ? Array.from(this._selectedProducts) : []}
        .sortable=${true}
        .sortBy=${this._sortBy}
        .sortDir=${this._sortDir}
        @selection-change=${this._handleSelectionChange}
        @sort-change=${this._handleSortChange}
        @product-click=${this._handleProductClick}
      ></merchello-product-table>
      <merchello-pagination
        .state=${this._getPaginationState()}
        .disabled=${this._isLoading}
        @page-change=${this._handlePageChange}
      ></merchello-pagination>
    `;
  }

  private _renderProductsContent(): unknown {
    if (this._isLoading) return this._renderLoadingState();
    if (this._errorMessage) return this._renderErrorState();
    if (this._products.length === 0) return this._renderEmptyState();
    return this._renderProductsTable();
  }

  override render() {
    return html`
      <umb-body-layout header-fit-height main-no-padding>
        <div class="products-container layout-container">
          <div class="filters">
            <div class="filters-top">
              <div class="search-box">
                <uui-input
                  type="search"
                  placeholder=${localizeTerm(this, "merchelloProducts_searchByNameOrSku", "Search by name or SKU...")}
                  .value=${this._pendingSearchTerm}
                  @input=${this._handleSearchInput}
                  label=${localizeTerm(this, "merchelloProducts_searchProducts", "Search products")}>
                  <uui-icon name="icon-search" slot="prepend"></uui-icon>
                  ${this._pendingSearchTerm
                    ? html`<uui-button
                        slot="append"
                        compact
                        look="secondary"
                        label=${localizeTerm(this, "merchelloProducts_clearSearch", "Clear search")}
                        @click=${this._handleSearchClear}>
                        <uui-icon name="icon-wrong"></uui-icon>
                      </uui-button>`
                    : ""}
                </uui-input>
              </div>
              <div class="primary-filters">
                <uui-select
                  label=${localizeTerm(this, "merchelloCommon_status", "Status")}
                  .options=${this._getStatusFilterOptions()}
                  @change=${this._handleStatusFilterChange}></uui-select>
                <uui-select
                  label=${localizeTerm(this, "merchelloProducts_sortBy", "Sort By")}
                  .options=${this._getSortOptions()}
                  @change=${this._handleSortSelectChange}></uui-select>
              </div>
              <div class="header-actions">
                <merchello-bulk-actions-slot
                  target="products"
                  .selectedIds=${Array.from(this._selectedProducts)}
                  .storeId=${getActiveStoreId() ?? null}
                  @merchello-bulk-action=${() => {
                    this._clearSelection();
                    void this._loadProducts();
                  }}
                ></merchello-bulk-actions-slot>
                ${this._selectedProducts.size > 0
                  ? html`
                      <div class="selection-summary">
                        <span class="selection-count">
                          ${localizeTerm(this, "merchelloCommon_itemsSelected", "%0% selected", this._selectedProducts.size)}
                        </span>
                        ${this._selectedProducts.size > MerchelloProductsListElement.MAX_BULK_EDIT_PRODUCTS
                          ? html`
                              <span class="selection-limit-note">
                                ${localizeTerm(
                                  this,
                                  "merchelloProducts_bulkEditLimitBadge",
                                  "Max %0% per bulk edit",
                                  MerchelloProductsListElement.MAX_BULK_EDIT_PRODUCTS,
                                )}
                              </span>
                            `
                          : nothing}
                        <uui-button
                          look="default"
                          compact
                          label=${localizeTerm(this, "merchelloProducts_clearSelection", "Clear selection")}
                          @click=${this._clearSelection}>
                          ${localizeTerm(this, "merchelloProducts_clearSelection", "Clear selection")}
                        </uui-button>
                      </div>
                    `
                  : nothing}
                ${this._selectedProducts.size > 0 && this.#permissions.has(MERCHELLO_PERMISSIONS.catalogWrite)
                  ? html`
                      <uui-button
                        look="secondary"
                        label=${localizeTerm(this, "merchelloProducts_bulkEditCount", "Bulk Edit (%0%)", this._selectedProducts.size)}
                        @click=${this._handleBulkEditSelected}>
                        ${localizeTerm(this, "merchelloProducts_bulkEditCount", "Bulk Edit (%0%)", this._selectedProducts.size)}
                      </uui-button>
                    `
                  : nothing}
                ${this._selectedProducts.size === 1 && this.#permissions.has(MERCHELLO_PERMISSIONS.catalogWrite)
                  ? html`
                      <uui-button
                        look="secondary"
                        label=${localizeTerm(this, "merchelloProducts_clone", "Clone")}
                        @click=${this._handleCloneSelected}>
                        ${localizeTerm(this, "merchelloProducts_clone", "Clone")}
                      </uui-button>
                    `
                  : nothing}
                ${this._selectedProducts.size > 0 && this.#permissions.has(MERCHELLO_PERMISSIONS.catalogDelete)
                  ? html`
                      <uui-button
                        look="primary"
                        color="danger"
                        label=${localizeTerm(this, "merchelloProducts_deleteProducts", "Delete products")}
                        ?disabled=${this._isDeleting}
                        @click=${this._handleDeleteSelected}>
                        ${this._isDeleting
                          ? localizeTerm(this, "merchelloCommon_deleting", "Deleting...")
                          : localizeTerm(this, "merchelloProducts_deleteCount", "Delete (%0%)", this._selectedProducts.size)}
                      </uui-button>
                    `
                  : nothing}
                ${this.#permissions.has(MERCHELLO_PERMISSIONS.catalogWrite)
                  ? html`<uui-button
                      look="primary"
                      color="positive"
                      label=${localizeTerm(this, "merchelloProducts_addProduct", "Add Product")}
                      @click=${this._handleAddProduct}>
                      ${localizeTerm(this, "merchelloProducts_addProduct", "Add Product")}
                    </uui-button>`
                  : nothing}
              </div>
            </div>
            <div class="filters-row">
              <div class="filter-dropdowns">
                <uui-select
                  label=${localizeTerm(this, "merchelloProducts_productType", "Product Type")}
                  .options=${this._getProductTypeOptions()}
                  @change=${this._handleProductTypeChange}></uui-select>
                <uui-select
                  label=${localizeTerm(this, "merchelloProducts_collection", "Collection")}
                  .options=${this._getCollectionOptions()}
                  @change=${this._handleCollectionChange}></uui-select>
                ${this._vendors.length > 0 || this._vendorFilter
                  ? html`<uui-select
                      label=${localizeTerm(this, "merchelloProducts_vendor", "Vendor")}
                      .options=${this._getVendorOptions()}
                      @change=${this._handleVendorChange}></uui-select>`
                  : nothing}
                ${this._tags.length > 0 || this._tagFilter
                  ? html`<uui-select
                      label=${localizeTerm(this, "merchelloProducts_tags", "Tags")}
                      .options=${this._getTagOptions()}
                      @change=${this._handleTagChange}></uui-select>`
                  : nothing}
                <uui-select
                  label=${localizeTerm(this, "merchelloProducts_availability", "Availability")}
                  .options=${this._getAvailabilityOptions()}
                  @change=${this._handleAvailabilityChange}></uui-select>
                <uui-select
                  label=${localizeTerm(this, "merchelloProducts_stockStatus", "Stock Status")}
                  .options=${this._getStockStatusOptions()}
                  @change=${this._handleStockStatusChange}></uui-select>
                ${this._hasActiveFilters()
                  ? html`
                      <uui-button
                        look="secondary"
                        label=${localizeTerm(this, "merchelloProducts_resetFilters", "Reset filters")}
                        @click=${this._handleResetFilters}>
                        ${localizeTerm(this, "merchelloCommon_reset", "Reset")}
                      </uui-button>
                    `
                  : nothing}
              </div>
            </div>
          </div>
          ${this._renderProductsContent()}
        </div>
      </umb-body-layout>
    `;
  }

  static override readonly styles = [
    collectionLayoutStyles,
    css`
    :host { display: block; height: 100%; background: var(--uui-color-background); }
    .search-box { flex: 1 1 240px; min-width: 220px; max-width: 400px; }
    .search-box uui-icon[slot="prepend"] { margin-inline-start: 2px; color: var(--uui-color-text-alt); }
    .primary-filters { display: flex; gap: var(--uui-size-space-2); align-items: center; flex-wrap: wrap; }
    .primary-filters uui-select { min-width: 140px; }
    .filters-row {
      display: flex;
      align-items: center;
      flex-wrap: wrap;
      gap: var(--uui-size-space-2);
      padding-top: var(--uui-size-space-2);
      border-top: 1px solid var(--uui-color-divider, var(--uui-color-border));
    }
    .filter-dropdowns { display: flex; gap: var(--uui-size-space-2); flex-wrap: wrap; align-items: center; }
    .filter-dropdowns uui-select { min-width: 130px; }
    .filter-dropdowns uui-button { align-self: stretch; }
    .loading { display: flex; justify-content: center; padding: var(--uui-size-space-6); }
    .error-banner {
      display: flex;
      gap: var(--uui-size-space-3);
      align-items: center;
      flex-wrap: wrap;
      padding: var(--uui-size-space-4);
      background: var(--uui-color-danger-standalone);
      color: var(--uui-color-danger-contrast);
      border-radius: var(--uui-border-radius);
    }
    .error-banner span { flex: 1; }
    .selection-summary {
      display: inline-flex;
      align-items: center;
      gap: var(--uui-size-space-2);
      padding: 2px var(--uui-size-space-2);
      border-radius: var(--uui-border-radius);
      background: var(--uui-color-surface-alt);
      border: 1px solid var(--uui-color-border);
      font-size: var(--uui-type-small-size);
    }
    .selection-count {
      font-weight: 600;
      font-variant-numeric: tabular-nums;
    }
    .selection-limit-note {
      padding: 2px 6px;
      border-radius: var(--uui-border-radius);
      background: var(--merchello-color-warning-status-background, #8a6500);
      color: #fff;
      font-size: 0.75rem;
      font-weight: 600;
    }
    merchello-pagination { padding: var(--uui-size-space-3); border-top: 1px solid var(--uui-color-border); }
  `,
  ];
}

export default MerchelloProductsListElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-products-list": MerchelloProductsListElement;
  }
}
