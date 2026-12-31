import { LitElement, html, css, nothing, customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { UMB_WORKSPACE_CONTEXT } from "@umbraco-cms/backoffice/workspace";
import { UMB_MODAL_MANAGER_CONTEXT, UMB_CONFIRM_MODAL } from "@umbraco-cms/backoffice/modal";
import type { UmbModalManagerContext } from "@umbraco-cms/backoffice/modal";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import { UMB_MEDIA_PICKER_MODAL } from "@umbraco-cms/backoffice/media";
import { UmbSorterController } from "@umbraco-cms/backoffice/sorter";
import "@umbraco-cms/backoffice/imaging";
import type {
  CollectionProductItemDto,
  CollectionRuleDto,
  CollectionRuleMatchMode,
  CollectionSortOrder,
  CollectionType,
  ProductCollectionDetailDto,
  ProductTagDto,
  ProductTypeDto,
} from "@products/types/product.types.js";
import type { MerchelloCollectionsWorkspaceContext } from "@collections/contexts/collections-workspace.context.js";
import type { CollectionRulesChangedDetail } from "@collections/components/collection-rules-builder.element.js";
import {
  COLLECTION_SORT_ORDERS,
  createDefaultCollectionRule,
  generateCollectionSlugPreview,
  getCollectionSortOrderKey,
} from "@collections/utils/collection-rules.utils.js";
import { MerchelloApi } from "@api/merchello-api.js";
import { MERCHELLO_PRODUCT_PICKER_MODAL } from "@shared/product-picker/product-picker-modal.token.js";
import {
  getCollectionsListHref,
  getProductDetailHref,
  navigateToCollectionsList,
  replaceToCollectionDetail,
} from "@shared/utils/navigation.js";
import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import { MerchelloPermissionsController } from "@permissions/controllers/permissions.controller.js";
import { MerchelloSaveShortcutController } from "@shared/controllers/save-shortcut.controller.js";
import { MERCHELLO_STORE_CHANGED_EVENT } from "@stores/services/active-store.store.js";
import { formatDateTime, formatNumber } from "@shared/utils/formatting.js";
import { localizeStatusLabel, localizeTerm } from "@localization/utils/localize.js";
import "@collections/components/collection-rules-builder.element.js";
import "@localization/components/simple-translation-panel.element.js";
import "@shared/components/merchello-empty-state.element.js";

const COLLECTION_PRODUCTS_PAGE_SIZE = 50;

interface CollectionFormState {
  name: string;
  slug: string;
  description: string;
  imageMediaKey: string | null;
  imageUrl: string | null;
  pageTitle: string;
  metaDescription: string;
  noIndex: boolean;
  defaultSortOrder: CollectionSortOrder;
  collectionType: CollectionType;
  ruleMatchMode: CollectionRuleMatchMode;
  rules: CollectionRuleDto[];
}

@customElement("merchello-collection-detail")
export class MerchelloCollectionDetailElement extends UmbElementMixin(LitElement) {
  @state() private _collection: ProductCollectionDetailDto | undefined;
  @state() private _isNew = true;
  @state() private _isLoading = false;
  @state() private _loadError: string | undefined;
  @state() private _isSaving = false;
  @state() private _isDeleting = false;
  @state() private _isRefreshing = false;
  @state() private _slugManuallyEdited = false;
  @state() private _fieldErrors: Record<string, string> = {};
  @state() private _currencySymbol = "$";
  @state() private _currencyCode = "USD";

  @state() private _form: CollectionFormState = this._createEmptyForm();

  // Products in collection state
  @state() private _products: CollectionProductItemDto[] = [];
  @state() private _productsPage = 1;
  @state() private _productsTotalPages = 1;
  @state() private _productsTotalItems = 0;
  @state() private _productsSearch = "";
  @state() private _isLoadingProducts = false;
  @state() private _isMutatingProducts = false;
  @state() private _removingProductId: string | null = null;

  // Smart rule builder lookups
  @state() private _productTypes: ProductTypeDto[] = [];
  @state() private _knownVendors: string[] = [];
  @state() private _knownTags: ProductTagDto[] = [];

  #workspaceContext?: MerchelloCollectionsWorkspaceContext;
  #modalManager?: UmbModalManagerContext;
  #notificationContext?: UmbNotificationContext;
  #permissions = new MerchelloPermissionsController(this);
  #saveShortcut: MerchelloSaveShortcutController;
  #isConnected = false;
  #initialSnapshot = "";
  #productsLoadSeq = 0;
  #searchDebounceHandle?: number;
  #isReorderInFlight = false;
  #pendingReorderIds: string[] | null = null;
  #reorderDebounceHandle?: number;

  #productSorter = new UmbSorterController<CollectionProductItemDto>(this, {
    getUniqueOfElement: (el) => el.getAttribute("data-product-id") ?? "",
    getUniqueOfModel: (model) => model.productRootId,
    identifier: "Merchello.CollectionProducts.Sorter",
    itemSelector: ".sortable-product-row",
    containerSelector: ".sortable-products-list",
    onChange: ({ model }) => {
      if (!this._canDragReorder) return;
      this._products = model;
      this._queueReorder(model.map((p) => p.productRootId));
    },
  });

  constructor() {
    super();

    this.#saveShortcut = new MerchelloSaveShortcutController(this, {
      onSave: () => this._handleSave(),
      canSave: () => this._canWrite && !this._isSaving && !this._isLoading && (this._isNew || this._isDirty),
      isDirty: () => this._isDirty,
      sameWorkspacePrefix: () => (this._collection?.id ? `edit/collections/${this._collection.id}` : undefined),
    });

    this.consumeContext(UMB_MODAL_MANAGER_CONTEXT, (ctx) => {
      this.#modalManager = ctx;
    });
    this.consumeContext(UMB_NOTIFICATION_CONTEXT, (ctx) => {
      this.#notificationContext = ctx;
    });
    this.consumeContext(UMB_WORKSPACE_CONTEXT, (ctx) => {
      this.#workspaceContext = ctx as MerchelloCollectionsWorkspaceContext;
      if (!this.#workspaceContext) return;
      this._isNew = this.#workspaceContext.isNew;

      this.observe(
        this.#workspaceContext.collection,
        (collection) => {
          this._collection = collection;
          this._isNew = this.#workspaceContext?.isNew ?? !collection?.id;
          if (collection) {
            this._hydrateForm(collection);
            if (collection.id) {
              this._productsPage = 1;
              this._productsSearch = "";
              void this._loadCollectionProducts(collection.id);
            } else {
              this._products = [];
              this._productsTotalItems = 0;
              this._productsTotalPages = 1;
            }
          }
        },
        "_collection",
      );

      this.observe(
        this.#workspaceContext.isLoading,
        (loading) => {
          this._isLoading = loading;
        },
        "_isLoading",
      );

      this.observe(
        this.#workspaceContext.loadError,
        (err) => {
          this._loadError = err;
        },
        "_loadError",
      );
    });
  }

  #handleStoreChanged = (): void => {
    void this._loadLookups();
    if (this._collection?.id) {
      void this.#workspaceContext?.reload();
    }
  };

  override connectedCallback(): void {
    super.connectedCallback();
    this.#isConnected = true;
    window.addEventListener(MERCHELLO_STORE_CHANGED_EVENT, this.#handleStoreChanged);
    void this._loadLookups();
  }

  override disconnectedCallback(): void {
    window.removeEventListener(MERCHELLO_STORE_CHANGED_EVENT, this.#handleStoreChanged);
    this.#isConnected = false;
    this.#productSorter.disable();
    if (this.#searchDebounceHandle !== undefined) {
      window.clearTimeout(this.#searchDebounceHandle);
      this.#searchDebounceHandle = undefined;
    }
    if (this.#reorderDebounceHandle !== undefined) {
      window.clearTimeout(this.#reorderDebounceHandle);
      this.#reorderDebounceHandle = undefined;
      if (this.#pendingReorderIds && this._collection?.id) {
        const pendingIds = this.#pendingReorderIds;
        this.#pendingReorderIds = null;
        void MerchelloApi.reorderCollectionProducts(this._collection.id, pendingIds);
      }
    }
    super.disconnectedCallback();
  }

  protected override updated(): void {
    if (this._canDragReorder) {
      this.#productSorter.enable();
      this.#productSorter.setModel(this._products);
    } else {
      this.#productSorter.disable();
    }
  }

  private get _canWrite(): boolean {
    return this.#permissions.has(MERCHELLO_PERMISSIONS.catalogWrite);
  }

  private get _canDelete(): boolean {
    return this.#permissions.has(MERCHELLO_PERMISSIONS.catalogDelete);
  }

  private get _canDragReorder(): boolean {
    return (
      this._canWrite &&
      !this._isNew &&
      !this._isLoadingProducts &&
      this._form.defaultSortOrder === "Featured" &&
      !this._productsSearch.trim() &&
      this._products.length > 1
    );
  }

  private get _isDirty(): boolean {
    if (!this.#initialSnapshot) return false;
    return this._serializeForm(this._form) !== this.#initialSnapshot;
  }

  private _createEmptyForm(): CollectionFormState {
    return {
      name: "",
      slug: "",
      description: "",
      imageMediaKey: null,
      imageUrl: null,
      pageTitle: "",
      metaDescription: "",
      noIndex: false,
      defaultSortOrder: "Featured",
      collectionType: "Manual",
      ruleMatchMode: "All",
      rules: [],
    };
  }

  private _hydrateForm(collection: ProductCollectionDetailDto): void {
    this._form = {
      name: collection.name ?? "",
      slug: collection.slug ?? "",
      description: collection.description ?? "",
      imageMediaKey: collection.imageMediaKey ?? null,
      imageUrl: collection.imageUrl ?? null,
      pageTitle: collection.pageTitle ?? "",
      metaDescription: collection.metaDescription ?? "",
      noIndex: Boolean(collection.noIndex),
      defaultSortOrder: collection.defaultSortOrder ?? "Featured",
      collectionType: collection.collectionType ?? "Manual",
      ruleMatchMode: collection.ruleMatchMode ?? "All",
      rules: (collection.rules ?? []).map((r) => ({ ...r })),
    };
    this._slugManuallyEdited = Boolean(collection.id && collection.slug);
    this._fieldErrors = {};
    this.#initialSnapshot = this._serializeForm(this._form);
  }

  private _serializeForm(form: CollectionFormState): string {
    return JSON.stringify({
      name: form.name,
      slug: form.slug,
      description: form.description,
      imageMediaKey: form.imageMediaKey,
      pageTitle: form.pageTitle,
      metaDescription: form.metaDescription,
      noIndex: form.noIndex,
      defaultSortOrder: form.defaultSortOrder,
      collectionType: form.collectionType,
      ruleMatchMode: form.ruleMatchMode,
      rules: form.rules,
    });
  }

  private async _loadLookups(): Promise<void> {
    const [settingsRes, typesRes, vendorsRes, tagsRes] = await Promise.all([
      MerchelloApi.getSettings(),
      MerchelloApi.getProductTypes(),
      MerchelloApi.getProductVendors(undefined, 100),
      MerchelloApi.getProductTags(undefined, 100),
    ]);

    if (!this.#isConnected) return;

    if (settingsRes.data) {
      this._currencySymbol = settingsRes.data.currencySymbol || "$";
      this._currencyCode = settingsRes.data.currencyCode || "USD";
    }
    this._productTypes = typesRes.data ?? [];
    this._knownVendors = vendorsRes.data ?? [];
    this._knownTags = tagsRes.data ?? [];
  }

  private async _loadCollectionProducts(collectionId: string, showSpinner = true): Promise<void> {
    const seq = ++this.#productsLoadSeq;
    if (showSpinner) {
      this._isLoadingProducts = true;
    }

    const { data, error } = await MerchelloApi.getCollectionProducts(collectionId, {
      page: this._productsPage,
      pageSize: COLLECTION_PRODUCTS_PAGE_SIZE,
      search: this._productsSearch,
      sortOrder: this._form.defaultSortOrder,
    });

    if (!this.#isConnected || seq !== this.#productsLoadSeq) return;
    this._isLoadingProducts = false;

    if (error) {
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(this, "merchelloStatus_error", "Error"),
          message: error.message,
        },
      });
      return;
    }

    this._products = data?.items ?? [];
    this._productsTotalItems = data?.totalItems ?? 0;
    this._productsTotalPages = Math.max(1, data?.totalPages ?? 1);
    this._productsPage = Math.min(this._productsTotalPages, Math.max(1, data?.pageIndex ?? 1));
    this.#productSorter.setModel(this._products);
  }

  private _handleNameInput(event: Event): void {
    const name = (event.target as HTMLInputElement).value;
    const slug = this._slugManuallyEdited ? this._form.slug : generateCollectionSlugPreview(name);
    this._form = { ...this._form, name, slug };
    this._clearFieldError("name");
  }

  private _handleSlugInput(event: Event): void {
    const slug = (event.target as HTMLInputElement).value;
    this._slugManuallyEdited = true;
    this._form = { ...this._form, slug };
    this._clearFieldError("slug");
  }

  private _handleCollectionTypeChange(collectionType: CollectionType): void {
    if (!this._canWrite || this._form.collectionType === collectionType) return;
    const nextRules =
      collectionType === "Automated" && this._form.rules.length === 0
        ? [createDefaultCollectionRule("Tag")]
        : this._form.rules;
    this._form = {
      ...this._form,
      collectionType,
      rules: nextRules,
    };
    this._clearFieldError("rules");
  }

  private _handleRulesChanged(event: CustomEvent<CollectionRulesChangedDetail>): void {
    this._form = {
      ...this._form,
      ruleMatchMode: event.detail.ruleMatchMode,
      rules: event.detail.rules,
    };
    this._clearFieldError("rules");
  }

  private _handleSortOrderChange(event: Event): void {
    const sortOrder = (event.target as HTMLSelectElement).value as CollectionSortOrder;
    this._form = { ...this._form, defaultSortOrder: sortOrder };
    if (this._collection?.id) {
      this._productsPage = 1;
      void this._loadCollectionProducts(this._collection.id);
    }
  }

  private async _openMediaPicker(): Promise<void> {
    if (!this._canWrite || !this.#modalManager) return;

    const modal = this.#modalManager.open(this, UMB_MEDIA_PICKER_MODAL, {
      data: {
        multiple: false,
      },
      value: {
        selection: this._form.imageMediaKey ? [this._form.imageMediaKey] : [],
      },
    });

    try {
      const result = await modal.onSubmit();
      if (!this.#isConnected) return;
      const selectedKey = result?.selection?.[0];
      if (selectedKey) {
        this._form = {
          ...this._form,
          imageMediaKey: selectedKey,
          imageUrl: null,
        };
      }
    } catch {
      // Cancelled
    }
  }

  private _clearImage(): void {
    if (!this._canWrite) return;
    this._form = {
      ...this._form,
      imageMediaKey: null,
      imageUrl: null,
    };
  }

  private _clearFieldError(field: string): void {
    if (!this._fieldErrors[field]) return;
    const { [field]: _, ...rest } = this._fieldErrors;
    this._fieldErrors = rest;
  }

  private _validate(): boolean {
    const errors: Record<string, string> = {};
    if (!this._form.name.trim()) {
      errors.name = localizeTerm(this, "merchelloCollections_nameRequired", "Collection name is required");
    }

    if (this._form.collectionType === "Automated") {
      if (this._form.rules.length === 0) {
        errors.rules = localizeTerm(
          this,
          "merchelloCollections_ruleRequired",
          "Automated collections require at least one condition.",
        );
      } else if (this._form.rules.some((r) => !r.value.trim())) {
        errors.rules = localizeTerm(
          this,
          "merchelloCollections_ruleValueRequired",
          "Every condition must specify a value.",
        );
      }
    }

    this._fieldErrors = errors;
    return Object.keys(errors).length === 0;
  }

  private async _handleSave(): Promise<void> {
    if (!this._canWrite || this._isSaving) return;
    if (!this._validate()) {
      this.#notificationContext?.peek("warning", {
        data: {
          headline: localizeTerm(this, "merchelloCollections_validationErrorHeadline", "Validation error"),
          message: localizeTerm(
            this,
            "merchelloCollections_fixErrorsBeforeSaving",
            "Please fix the highlighted fields before saving.",
          ),
        },
      });
      return;
    }

    // Confirm when switching an existing Manual collection with products to Automated
    if (
      !this._isNew &&
      this._collection?.collectionType === "Manual" &&
      this._form.collectionType === "Automated" &&
      this._collection.productCount > 0 &&
      this.#modalManager
    ) {
      const confirmModal = this.#modalManager.open(this, UMB_CONFIRM_MODAL, {
        data: {
          headline: localizeTerm(
            this,
            "merchelloCollections_switchToAutomatedHeadline",
            "Switch to automated collection",
          ),
          content: localizeTerm(
            this,
            "merchelloCollections_switchToAutomatedConfirm",
            "Converting this manual collection to automated will replace its manually added products with products matching your rules. Products that do not match the rules will be removed.",
          ),
          confirmLabel: localizeTerm(this, "merchelloCollections_switchToAutomatedAction", "Convert and save"),
          color: "warning",
        },
      });
      try {
        await confirmModal.onSubmit();
      } catch {
        return;
      }
      if (!this.#isConnected) return;
    }

    // Flush any queued drag/button reorder before saving metadata
    if (this.#reorderDebounceHandle !== undefined) {
      window.clearTimeout(this.#reorderDebounceHandle);
      this.#reorderDebounceHandle = undefined;
    }
    if (this.#pendingReorderIds) {
      await this._flushReorderQueue();
      if (!this.#isConnected) return;
    }

    this._isSaving = true;

    if (this._isNew || !this._collection?.id) {
      const { data, error } = await MerchelloApi.createProductCollection({
        name: this._form.name.trim(),
        slug: this._form.slug.trim() || null,
        description: this._form.description.trim() || null,
        imageMediaKey: this._form.imageMediaKey,
        pageTitle: this._form.pageTitle.trim() || null,
        metaDescription: this._form.metaDescription.trim() || null,
        noIndex: this._form.noIndex,
        defaultSortOrder: this._form.defaultSortOrder,
        collectionType: this._form.collectionType,
        ruleMatchMode: this._form.ruleMatchMode,
        rules: this._form.collectionType === "Automated" ? this._form.rules : null,
      });

      if (!this.#isConnected) return;
      this._isSaving = false;

      if (error || !data) {
        this.#notificationContext?.peek("danger", {
          data: {
            headline: localizeTerm(this, "merchelloCollections_saveFailedHeadline", "Save failed"),
            message: error?.message || localizeTerm(this, "merchelloCollections_saveFailedMessage", "Could not save collection."),
          },
        });
        return;
      }

      this.#workspaceContext?.updateCollection(data);
      replaceToCollectionDetail(data.id);

      this.#notificationContext?.peek("positive", {
        data: {
          headline: localizeTerm(this, "merchelloCollections_createdHeadline", "Collection created"),
          message: localizeTerm(this, "merchelloCollections_createdMessage", "The collection has been created."),
        },
      });
      return;
    }

    const { data, error } = await MerchelloApi.updateProductCollection(this._collection.id, {
      name: this._form.name.trim(),
      slug: this._form.slug.trim(),
      description: this._form.description.trim(),
      imageMediaKey: this._form.imageMediaKey,
      clearImage: !this._form.imageMediaKey,
      pageTitle: this._form.pageTitle.trim(),
      metaDescription: this._form.metaDescription.trim(),
      noIndex: this._form.noIndex,
      defaultSortOrder: this._form.defaultSortOrder,
      collectionType: this._form.collectionType,
      ruleMatchMode: this._form.ruleMatchMode,
      rules: this._form.collectionType === "Automated" ? this._form.rules : [],
    });

    if (!this.#isConnected) return;
    this._isSaving = false;

    if (error || !data) {
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(this, "merchelloCollections_saveFailedHeadline", "Save failed"),
          message: error?.message || localizeTerm(this, "merchelloCollections_saveFailedMessage", "Could not save collection."),
        },
      });
      return;
    }

    this.#workspaceContext?.updateCollection(data);
    this.#notificationContext?.peek("positive", {
      data: {
        headline: localizeTerm(this, "merchelloCollections_updatedHeadline", "Collection updated"),
        message: localizeTerm(this, "merchelloCollections_updatedMessage", "The collection has been updated."),
      },
    });
  }

  private _handleDiscardChanges(): void {
    if (!this._collection) return;
    this._hydrateForm(this._collection);
  }

  private async _handleRefreshSmartCollection(): Promise<void> {
    if (
      !this._collection?.id ||
      this._collection.collectionType !== "Automated" ||
      this._isRefreshing ||
      !this._canWrite ||
      this._isDirty
    ) {
      return;
    }
    this._isRefreshing = true;

    const { data, error } = await MerchelloApi.refreshSmartCollection(this._collection.id);
    if (!this.#isConnected) return;
    this._isRefreshing = false;

    if (error || !data) {
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(this, "merchelloCollections_refreshFailedHeadline", "Refresh failed"),
          message: error?.message || localizeTerm(this, "merchelloCollections_refreshFailedMessage", "Could not refresh automated collection."),
        },
      });
      return;
    }

    this.#notificationContext?.peek("positive", {
      data: {
        headline: localizeTerm(this, "merchelloCollections_refreshedHeadline", "Collection refreshed"),
        message: localizeTerm(
          this,
          "merchelloCollections_refreshedMessage",
          "Evaluated rules: %0% added, %1% removed (%2% total).",
          formatNumber(data.addedCount, 0),
          formatNumber(data.removedCount, 0),
          formatNumber(data.totalProductCount, 0),
        ),
      },
    });

    this._collection = {
      ...this._collection,
      productCount: data.totalProductCount,
      lastEvaluatedAtUtc: data.evaluatedAtUtc,
    };
    await this._loadCollectionProducts(this._collection.id, false);
  }

  private async _handleDelete(): Promise<void> {
    if (!this._collection?.id || !this._canDelete || this._isDeleting) return;

    const count = this._collection.productCount;
    const content =
      count > 0
        ? count === 1
          ? localizeTerm(
              this,
              "merchelloCollections_deleteConfirmAssignedSingular",
              'Delete "%0%"? It is currently assigned to %1% product and will be removed from that product. This action cannot be undone.',
              this._collection.name,
              count,
            )
          : localizeTerm(
              this,
              "merchelloCollections_deleteConfirmAssignedPlural",
              'Delete "%0%"? It is currently assigned to %1% products and will be removed from those products. This action cannot be undone.',
              this._collection.name,
              count,
            )
        : localizeTerm(
            this,
            "merchelloCollections_deleteConfirm",
            'Delete "%0%"? This action cannot be undone.',
            this._collection.name,
          );

    const modal = this.#modalManager?.open(this, UMB_CONFIRM_MODAL, {
      data: {
        headline: localizeTerm(this, "merchelloCollections_deleteHeadline", "Delete collection"),
        content,
        confirmLabel: localizeTerm(this, "merchelloCommon_delete", "Delete"),
        color: "danger",
      },
    });

    try {
      await modal?.onSubmit();
    } catch {
      return;
    }

    if (!this.#isConnected) return;
    this._isDeleting = true;

    const { error } = await MerchelloApi.deleteProductCollection(this._collection.id);
    if (!this.#isConnected) return;
    this._isDeleting = false;

    if (error) {
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(this, "merchelloCollections_deleteFailedHeadline", "Delete failed"),
          message: error.message || localizeTerm(this, "merchelloCollections_deleteFailedMessage", "Could not delete collection."),
        },
      });
      return;
    }

    this.#notificationContext?.peek("positive", {
      data: {
        headline: localizeTerm(this, "merchelloCollections_deletedHeadline", "Collection deleted"),
        message: localizeTerm(this, "merchelloCollections_deletedMessage", "The collection has been deleted."),
      },
    });

    this.#saveShortcut.allowNextNavigation();
    navigateToCollectionsList();
  }

  private async _handleAddProducts(): Promise<void> {
    if (!this._collection?.id || !this._canWrite || !this.#modalManager || this._isMutatingProducts) return;

    const existingIds = this._products.map((p) => p.productRootId);
    const modal = this.#modalManager.open(this, MERCHELLO_PRODUCT_PICKER_MODAL, {
      data: {
        config: {
          currencySymbol: this._currencySymbol,
          currencyCode: this._currencyCode,
          propertyEditorMode: true,
          selectRoots: true,
          showAddons: false,
          excludeProductIds: existingIds,
        },
      },
    });

    const result = await modal.onSubmit().catch(() => undefined);
    if (!this.#isConnected || !result?.selections?.length) return;

    const selectedRootIds = [...new Set(result.selections.map((s) => s.productRootId || s.productId).filter(Boolean))];
    if (selectedRootIds.length === 0) return;

    this._isMutatingProducts = true;
    const { data, error } = await MerchelloApi.addProductsToCollection(this._collection.id, selectedRootIds);
    if (!this.#isConnected) return;
    this._isMutatingProducts = false;

    if (error) {
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(this, "merchelloCollections_addProductsFailed", "Could not add products"),
          message: error.message,
        },
      });
      return;
    }

    if (this._collection && data) {
      this._collection = { ...this._collection, productCount: data.totalProductCount };
    }

    this.#notificationContext?.peek("positive", {
      data: {
        headline: localizeTerm(this, "merchelloCollections_productsAddedHeadline", "Products added"),
        message: localizeTerm(
          this,
          "merchelloCollections_productsAddedMessage",
          "Added %0% product(s) to this collection.",
          String(data?.affectedCount ?? selectedRootIds.length),
        ),
      },
    });

    await this._loadCollectionProducts(this._collection!.id, false);
  }

  private async _handleRemoveProduct(product: CollectionProductItemDto): Promise<void> {
    if (!this._collection?.id || !this._canWrite || this._removingProductId) return;

    if (this.#modalManager) {
      const confirmModal = this.#modalManager.open(this, UMB_CONFIRM_MODAL, {
        data: {
          headline: localizeTerm(this, "merchelloCollections_removeProductHeadline", "Remove product"),
          content: localizeTerm(
            this,
            "merchelloCollections_removeProductConfirm",
            'Remove "%0%" from this collection? The product itself will not be deleted.',
            product.rootName,
          ),
          confirmLabel: localizeTerm(this, "merchelloCommon_remove", "Remove"),
          color: "danger",
        },
      });
      try {
        await confirmModal.onSubmit();
      } catch {
        return;
      }
      if (!this.#isConnected) return;
    }

    this._removingProductId = product.productRootId;
    const { data, error } = await MerchelloApi.removeProductFromCollection(
      this._collection.id,
      product.productRootId,
    );
    if (!this.#isConnected) return;
    this._removingProductId = null;

    if (error) {
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(this, "merchelloCollections_removeProductFailed", "Could not remove product"),
          message: error.message,
        },
      });
      return;
    }

    if (this._collection && data) {
      this._collection = { ...this._collection, productCount: data.totalProductCount };
    }

    await this._loadCollectionProducts(this._collection!.id, false);
  }

  private _handleProductsSearchInput(event: Event): void {
    this._productsSearch = (event.target as HTMLInputElement).value;
    if (this.#searchDebounceHandle !== undefined) {
      window.clearTimeout(this.#searchDebounceHandle);
    }

    this.#searchDebounceHandle = window.setTimeout(() => {
      this.#searchDebounceHandle = undefined;
      if (this._collection?.id) {
        this._productsPage = 1;
        void this._loadCollectionProducts(this._collection.id);
      }
    }, 250);
  }

  private _handleProductsSearchClear(): void {
    if (this.#searchDebounceHandle !== undefined) {
      window.clearTimeout(this.#searchDebounceHandle);
      this.#searchDebounceHandle = undefined;
    }
    this._productsSearch = "";
    if (this._collection?.id) {
      this._productsPage = 1;
      void this._loadCollectionProducts(this._collection.id);
    }
  }

  private _moveProduct(index: number, delta: -1 | 1): void {
    if (!this._canDragReorder) return;
    const target = index + delta;
    if (target < 0 || target >= this._products.length) return;

    const next = [...this._products];
    const [moved] = next.splice(index, 1);
    next.splice(target, 0, moved);
    this._products = next;
    this.#productSorter.setModel(next);
    this._queueReorder(next.map((p) => p.productRootId));
  }

  private _queueReorder(orderedIds: string[]): void {
    this.#pendingReorderIds = [...new Set(orderedIds)];
    if (this.#reorderDebounceHandle !== undefined) {
      window.clearTimeout(this.#reorderDebounceHandle);
    }

    this.#reorderDebounceHandle = window.setTimeout(() => {
      this.#reorderDebounceHandle = undefined;
      void this._flushReorderQueue();
    }, 200);
  }

  private async _flushReorderQueue(): Promise<void> {
    if (this.#isReorderInFlight || !this._collection?.id) return;
    this.#isReorderInFlight = true;

    try {
      while (this.#pendingReorderIds && this.#isConnected && this._collection?.id) {
        const orderedIds = this.#pendingReorderIds;
        this.#pendingReorderIds = null;

        const { error } = await MerchelloApi.reorderCollectionProducts(this._collection.id, orderedIds);
        if (!this.#isConnected) return;

        if (error) {
          this.#notificationContext?.peek("danger", {
            data: {
              headline: localizeTerm(this, "merchelloCollections_reorderFailed", "Reorder failed"),
              message: error.message,
            },
          });
          this.#pendingReorderIds = null;
          await this._loadCollectionProducts(this._collection.id, false);
          break;
        }
      }
    } finally {
      this.#isReorderInFlight = false;
    }
  }

  private async _handleProductsPageChange(nextPage: number): Promise<void> {
    if (!this._collection?.id || nextPage < 1 || nextPage > this._productsTotalPages) return;
    if (this.#reorderDebounceHandle !== undefined) {
      window.clearTimeout(this.#reorderDebounceHandle);
      this.#reorderDebounceHandle = undefined;
    }
    if (this.#pendingReorderIds) {
      await this._flushReorderQueue();
      if (!this.#isConnected) return;
    }
    this._productsPage = nextPage;
    void this._loadCollectionProducts(this._collection.id);
  }

  private _handleTypeCardKeydown(event: KeyboardEvent, currentType: CollectionType): void {
    if (!this._canWrite) return;
    if (event.key === "ArrowLeft" || event.key === "ArrowRight" || event.key === "ArrowUp" || event.key === "ArrowDown") {
      event.preventDefault();
      const nextType: CollectionType = currentType === "Manual" ? "Automated" : "Manual";
      this._handleCollectionTypeChange(nextType);
      const nextBtn = this.shadowRoot?.querySelector<HTMLButtonElement>(`button[data-collection-type="${nextType}"]`);
      nextBtn?.focus();
    }
  }

  private _renderProductsSection(): unknown {
    const isCreate = this._isNew || !this._collection?.id;
    const isPersistedManual = this._collection?.collectionType === "Manual";
    const isTypePendingChange = !isCreate && this._collection != null && this._form.collectionType !== this._collection.collectionType;
    const isFeatured = this._form.defaultSortOrder === "Featured";
    const sortOptions = COLLECTION_SORT_ORDERS.map((order) => {
      const info = getCollectionSortOrderKey(order);
      return {
        name: localizeTerm(this, info.key, info.fallback),
        value: order,
        selected: this._form.defaultSortOrder === order,
      };
    });

    const boxHeadline = isCreate
      ? localizeTerm(this, "merchello_products", "Products")
      : localizeTerm(
          this,
          "merchelloCollections_productsCountHeadline",
          "Products (%0%)",
          formatNumber(this._productsTotalItems, 0),
        );

    return html`
      <uui-box headline=${boxHeadline}>
        ${!isCreate && isPersistedManual && !isTypePendingChange && this._canWrite
          ? html`
              <div slot="header-actions">
                <uui-button
                  look="primary"
                  label=${localizeTerm(this, "merchelloCollections_addProducts", "Add products")}
                  ?disabled=${this._isMutatingProducts}
                  @click=${() => void this._handleAddProducts()}
                >
                  <uui-icon name="icon-add"></uui-icon>
                  ${localizeTerm(this, "merchelloCollections_addProducts", "Add products")}
                </uui-button>
              </div>
            `
          : nothing}

        ${isCreate
          ? html`
              <p class="section-hint">
                ${this._form.collectionType === "Automated"
                  ? localizeTerm(
                      this,
                      "merchelloCollections_productsAutomatedCreateHint",
                      "Save this collection to automatically populate matching products. Use \"Preview matching products\" above to inspect matches before saving.",
                    )
                  : localizeTerm(
                      this,
                      "merchelloCollections_productsManualCreateHint",
                      "Save this collection first to add, remove, and reorder products directly inside it.",
                    )}
              </p>
            `
          : html`
              <div class="products-toolbar">
                <uui-input
                  class="products-search"
                  type="search"
                  label=${localizeTerm(this, "merchelloCollections_searchProductsPlaceholder", "Search products in collection...")}
                  placeholder=${localizeTerm(this, "merchelloCollections_searchProductsPlaceholder", "Search products in collection...")}
                  .value=${this._productsSearch}
                  @input=${this._handleProductsSearchInput}
                >
                  <uui-icon name="icon-search" slot="prepend"></uui-icon>
                  ${this._productsSearch
                    ? html`
                        <uui-button
                          slot="append"
                          compact
                          look="secondary"
                          label=${localizeTerm(this, "merchelloCollections_clearSearch", "Clear search")}
                          @click=${this._handleProductsSearchClear}
                        >
                          <uui-icon name="icon-wrong"></uui-icon>
                        </uui-button>
                      `
                    : nothing}
                </uui-input>

                <div class="sort-picker">
                  <uui-label for="collection-default-sort">
                    ${localizeTerm(this, "merchelloCollections_sortOrderLabel", "Sort order")}
                  </uui-label>
                  <uui-select
                    id="collection-default-sort"
                    label=${localizeTerm(this, "merchelloCollections_sortOrderLabel", "Sort order")}
                    .options=${sortOptions}
                    ?disabled=${!this._canWrite}
                    @change=${this._handleSortOrderChange}
                  ></uui-select>
                </div>
              </div>

              ${isFeatured && this._products.length > 1 && !this._productsSearch.trim()
                ? html`
                    <p class="reorder-hint">
                      ${localizeTerm(
                        this,
                        "merchelloCollections_dragToReorderHint",
                        "Drag rows or use the arrow buttons to set the Featured merchandising order.",
                      )}
                    </p>
                  `
                : nothing}

              ${this._isLoadingProducts
                ? html`<div class="loading-inline"><uui-loader></uui-loader></div>`
                : this._products.length === 0
                  ? html`
                      <merchello-empty-state
                        icon="icon-box"
                        headline=${this._productsSearch.trim()
                          ? localizeTerm(this, "merchelloCollections_noMatchingProducts", "No matching products")
                          : localizeTerm(this, "merchelloCollections_noProductsYet", "No products in this collection yet")}
                        message=${this._productsSearch.trim()
                          ? localizeTerm(this, "merchelloCollections_noMatchingProductsMessage", "Try a different search term.")
                          : isPersistedManual
                            ? localizeTerm(
                                this,
                                "merchelloCollections_noManualProductsMessage",
                                "Use \"Add products\" to curate products in this collection.",
                              )
                            : localizeTerm(
                                this,
                                "merchelloCollections_noAutomatedProductsMessage",
                                "No products currently match this collection's rules.",
                              )}
                      ></merchello-empty-state>
                    `
                  : nothing}
            `}

        <!-- Always keep container mounted for UmbSorterController -->
        <div
          class="sortable-products-list"
          ?hidden=${isCreate || this._isLoadingProducts || this._products.length === 0}
        >
          ${this._products.map((product, index) => {
            const globalIndex = (this._productsPage - 1) * COLLECTION_PRODUCTS_PAGE_SIZE + index + 1;
            const isRemoving = this._removingProductId === product.productRootId;
            return html`
              <div class="sortable-product-row" data-product-id=${product.productRootId}>
                <div class="product-row-main">
                  ${this._canDragReorder
                    ? html`
                        <span
                          class="drag-handle"
                          title=${localizeTerm(this, "merchelloCollections_dragToReorder", "Drag to reorder")}
                        >
                          <uui-icon name="icon-navigation"></uui-icon>
                        </span>
                      `
                    : nothing}
                  ${isFeatured
                    ? html`<span class="order-index">${globalIndex}</span>`
                    : nothing}
                  <div class="product-thumb">
                    ${product.imageUrl
                      ? html`<img src=${product.imageUrl} alt="" loading="lazy" />`
                      : html`<uui-icon name="icon-box"></uui-icon>`}
                  </div>
                  <div class="product-info">
                    <div class="product-title-line">
                      <a class="product-link" href=${getProductDetailHref(product.productRootId)}>
                        ${product.rootName}
                      </a>
                      <span class="status-badge ${product.statusCssClass}">
                        ${localizeStatusLabel(this, product.statusLabel)}
                      </span>
                      ${!product.inStock
                        ? html`
                            <span class="status-badge out-of-stock">
                              ${localizeTerm(this, "merchelloCommon_outOfStock", "Out of stock")}
                            </span>
                          `
                        : nothing}
                    </div>
                    <div class="product-subline">
                      <span>${product.formattedPriceRange}</span>
                      ${product.sku ? html`<span>· ${product.sku}</span>` : nothing}
                      ${product.vendor ? html`<span>· ${product.vendor}</span>` : nothing}
                      ${product.variantCount > 1
                        ? html`<span>· ${localizeTerm(this, "merchelloCollections_variantCount", "%0% variants", String(product.variantCount))}</span>`
                        : nothing}
                    </div>
                  </div>
                </div>

                <div class="product-row-actions">
                  ${this._canDragReorder
                    ? html`
                        <div class="move-buttons">
                          <uui-button
                            compact
                            look="secondary"
                            label=${localizeTerm(this, "merchelloCollections_moveProductUp", "Move %0% up", product.rootName)}
                            ?disabled=${index === 0}
                            @click=${() => this._moveProduct(index, -1)}
                          >
                            <uui-icon name="icon-arrow-up"></uui-icon>
                          </uui-button>
                          <uui-button
                            compact
                            look="secondary"
                            label=${localizeTerm(this, "merchelloCollections_moveProductDown", "Move %0% down", product.rootName)}
                            ?disabled=${index === this._products.length - 1}
                            @click=${() => this._moveProduct(index, 1)}
                          >
                            <uui-icon name="icon-arrow-down"></uui-icon>
                          </uui-button>
                        </div>
                      `
                    : nothing}

                  ${isPersistedManual && !isTypePendingChange && this._canWrite
                    ? html`
                        <uui-button
                          compact
                          look="secondary"
                          color="danger"
                          label=${localizeTerm(
                            this,
                            "merchelloCollections_removeProductAria",
                            "Remove %0% from collection",
                            product.rootName,
                          )}
                          ?disabled=${isRemoving}
                          @click=${() => void this._handleRemoveProduct(product)}
                        >
                          <uui-icon name="icon-trash"></uui-icon>
                        </uui-button>
                      `
                    : nothing}
                </div>
              </div>
            `;
          })}
        </div>

        ${!isCreate && this._productsTotalPages > 1
          ? html`
              <div class="pagination-bar">
                <uui-button
                  compact
                  look="secondary"
                  label=${localizeTerm(this, "merchelloCommon_previous", "Previous")}
                  ?disabled=${this._productsPage <= 1 || this._isLoadingProducts}
                  @click=${() => this._handleProductsPageChange(this._productsPage - 1)}
                >
                  ${localizeTerm(this, "merchelloCommon_previous", "Previous")}
                </uui-button>
                <span class="page-indicator">
                  ${localizeTerm(
                    this,
                    "merchelloCollections_pageOf",
                    "Page %0% of %1%",
                    String(this._productsPage),
                    String(this._productsTotalPages),
                  )}
                </span>
                <uui-button
                  compact
                  look="secondary"
                  label=${localizeTerm(this, "merchelloCommon_next", "Next")}
                  ?disabled=${this._productsPage >= this._productsTotalPages || this._isLoadingProducts}
                  @click=${() => this._handleProductsPageChange(this._productsPage + 1)}
                >
                  ${localizeTerm(this, "merchelloCommon_next", "Next")}
                </uui-button>
              </div>
            `
          : nothing}
      </uui-box>
    `;
  }

  override render() {
    const showBody = !this._isLoading && !this._loadError;

    const headline = this._loadError
      ? localizeTerm(this, "merchello_collections", "Collections")
      : this._isLoading
        ? ""
        : this._isNew
          ? localizeTerm(this, "merchelloCollections_newCollection", "New collection")
          : this._form.name || localizeTerm(this, "merchelloCollections_untitledCollection", "Untitled collection");

    const saveLabel = this._isSaving
      ? localizeTerm(this, "merchelloCommon_saving", "Saving...")
      : this._isNew
        ? localizeTerm(this, "merchelloCollections_createCollection", "Create collection")
        : localizeTerm(this, "merchelloCommon_save", "Save");

    return html`
      <umb-body-layout header-fit-height main-no-padding>
        <uui-button
          slot="header"
          compact
          href=${getCollectionsListHref()}
          label=${localizeTerm(this, "merchelloCollections_backToCollections", "Back to collections")}
          class="back-button"
        >
          <uui-icon name="icon-arrow-left"></uui-icon>
        </uui-button>
        <div id="header" slot="header">
          <umb-icon name="icon-tag"></umb-icon>
          <h3 class="headline">${headline}</h3>
        </div>

        ${this._isLoading
          ? html`<div class="loading-page"><uui-loader></uui-loader></div>`
          : nothing}

        ${!this._isLoading && this._loadError
          ? html`
              <div class="detail-container">
                <uui-box>
                  <div class="error-banner" role="alert">
                    <uui-icon name="icon-alert"></uui-icon>
                    <span>
                      ${this._loadError === "NOT_FOUND"
                        ? localizeTerm(this, "merchelloCollections_notFound", "Collection not found.")
                        : this._loadError}
                    </span>
                    <uui-button
                      look="secondary"
                      label=${localizeTerm(this, "merchelloCollections_backToCollections", "Back to collections")}
                      @click=${() => navigateToCollectionsList()}
                    >
                      ${localizeTerm(this, "merchelloCollections_backToCollections", "Back to collections")}
                    </uui-button>
                  </div>
                </uui-box>
              </div>
            `
          : nothing}

        <div class="detail-container" ?hidden=${!showBody}>
          <div class="detail-grid">
            <div class="main-column">
              <!-- Basic Details -->
              <uui-box headline=${localizeTerm(this, "merchelloCollections_detailsHeadline", "Collection details")}>
                <div class="form-stack">
                  <uui-form-layout-item>
                    <uui-label slot="label" for="collection-name" required>
                      ${localizeTerm(this, "merchelloCollections_nameLabel", "Collection name")}
                    </uui-label>
                    <uui-input
                      id="collection-name"
                      label=${localizeTerm(this, "merchelloCollections_nameLabel", "Collection name")}
                      placeholder=${localizeTerm(this, "merchelloCollections_namePlaceholder", "e.g., Summer Sale")}
                      maxlength="500"
                      required
                      .value=${this._form.name}
                      ?disabled=${!this._canWrite}
                      @input=${this._handleNameInput}
                    ></uui-input>
                    ${this._fieldErrors.name
                      ? html`<span class="field-error" role="alert">${this._fieldErrors.name}</span>`
                      : nothing}
                  </uui-form-layout-item>

                  <uui-form-layout-item>
                    <uui-label slot="label" for="collection-slug">
                      ${localizeTerm(this, "merchelloCollections_slugLabel", "URL slug")}
                    </uui-label>
                    <uui-input
                      id="collection-slug"
                      label=${localizeTerm(this, "merchelloCollections_slugLabel", "URL slug")}
                      placeholder=${localizeTerm(this, "merchelloCollections_slugPlaceholder", "e.g., summer-sale")}
                      maxlength="500"
                      .value=${this._form.slug}
                      ?disabled=${!this._canWrite}
                      @input=${this._handleSlugInput}
                    ></uui-input>
                    <span class="field-hint">
                      ${localizeTerm(
                        this,
                        "merchelloCollections_slugHint",
                        "Web address for this collection (/collections/%0%). Leave blank to generate automatically from the name.",
                        this._form.slug || "slug",
                      )}
                    </span>
                  </uui-form-layout-item>

                  <uui-form-layout-item>
                    <uui-label slot="label" for="collection-description">
                      ${localizeTerm(this, "merchelloCollections_descriptionLabel", "Description")}
                    </uui-label>
                    <uui-textarea
                      id="collection-description"
                      label=${localizeTerm(this, "merchelloCollections_descriptionLabel", "Description")}
                      placeholder=${localizeTerm(
                        this,
                        "merchelloCollections_descriptionPlaceholder",
                        "Describe this collection for shoppers and landing pages...",
                      )}
                      rows="4"
                      .value=${this._form.description}
                      ?disabled=${!this._canWrite}
                      @input=${(e: Event) => {
                        this._form = { ...this._form, description: (e.target as HTMLTextAreaElement).value };
                      }}
                    ></uui-textarea>
                  </uui-form-layout-item>
                </div>
              </uui-box>

              <!-- Collection Type & Smart Rules -->
              <uui-box headline=${localizeTerm(this, "merchelloCollections_typeHeadline", "Collection type")}>
                ${!this._isNew && this._collection?.collectionType === "Automated" && this._form.collectionType === "Automated" && this._canWrite
                  ? html`
                      <div slot="header-actions">
                        <uui-button
                          look="secondary"
                          label=${localizeTerm(this, "merchelloCollections_refreshNow", "Refresh now")}
                          title=${this._isDirty
                            ? localizeTerm(this, "merchelloCollections_saveBeforeRefresh", "Save changes before refreshing")
                            : ""}
                          ?disabled=${this._isRefreshing || this._isDirty}
                          @click=${() => void this._handleRefreshSmartCollection()}
                        >
                          <uui-icon name="icon-sync"></uui-icon>
                          ${this._isRefreshing
                            ? localizeTerm(this, "merchelloCollections_refreshing", "Refreshing...")
                            : localizeTerm(this, "merchelloCollections_refreshNow", "Refresh now")}
                        </uui-button>
                      </div>
                    `
                  : nothing}

                <div class="type-selector" role="radiogroup" aria-label=${localizeTerm(this, "merchelloCollections_typeHeadline", "Collection type")}>
                  <button
                    type="button"
                    role="radio"
                    data-collection-type="Manual"
                    tabindex=${this._form.collectionType === "Manual" ? "0" : "-1"}
                    aria-checked=${this._form.collectionType === "Manual" ? "true" : "false"}
                    class="type-card ${this._form.collectionType === "Manual" ? "selected" : ""}"
                    ?disabled=${!this._canWrite}
                    @click=${() => this._handleCollectionTypeChange("Manual")}
                    @keydown=${(e: KeyboardEvent) => this._handleTypeCardKeydown(e, "Manual")}
                  >
                    <div class="type-card-header">
                      <uui-icon name="icon-hand-pointer"></uui-icon>
                      <strong>${localizeTerm(this, "merchelloCollections_typeManual", "Manual")}</strong>
                    </div>
                    <p>
                      ${localizeTerm(
                        this,
                        "merchelloCollections_typeManualDescription",
                        "Add products to this collection individually and curate their order.",
                      )}
                    </p>
                  </button>

                  <button
                    type="button"
                    role="radio"
                    data-collection-type="Automated"
                    tabindex=${this._form.collectionType === "Automated" ? "0" : "-1"}
                    aria-checked=${this._form.collectionType === "Automated" ? "true" : "false"}
                    class="type-card ${this._form.collectionType === "Automated" ? "selected" : ""}"
                    ?disabled=${!this._canWrite}
                    @click=${() => this._handleCollectionTypeChange("Automated")}
                    @keydown=${(e: KeyboardEvent) => this._handleTypeCardKeydown(e, "Automated")}
                  >
                    <div class="type-card-header">
                      <uui-icon name="icon-wand"></uui-icon>
                      <strong>${localizeTerm(this, "merchelloCollections_typeAutomated", "Automated (Smart)")}</strong>
                    </div>
                    <p>
                      ${localizeTerm(
                        this,
                        "merchelloCollections_typeAutomatedDescription",
                        "Automatically include existing and future products that match your conditions.",
                      )}
                    </p>
                  </button>
                </div>

                ${!this._isNew && this._collection && this._form.collectionType !== this._collection.collectionType
                  ? html`
                      <div class="type-change-notice" role="status">
                        <uui-icon name="icon-info"></uui-icon>
                        <span>
                          ${this._form.collectionType === "Automated"
                            ? localizeTerm(
                                this,
                                "merchelloCollections_pendingSwitchToAutomatedNotice",
                                "Save to switch to Automated: products will be populated automatically from your rules.",
                              )
                            : localizeTerm(
                                this,
                                "merchelloCollections_pendingSwitchToManualNotice",
                                "Save to switch to Manual: current products will be kept and can be managed manually.",
                              )}
                        </span>
                      </div>
                    `
                  : nothing}

                ${this._form.collectionType === "Automated"
                  ? html`
                      <div class="rules-section">
                        <merchello-collection-rules-builder
                          .ruleMatchMode=${this._form.ruleMatchMode}
                          .rules=${this._form.rules}
                          .readonly=${!this._canWrite}
                          .productTypes=${this._productTypes}
                          .knownVendors=${this._knownVendors}
                          .knownTags=${this._knownTags}
                          @rules-change=${this._handleRulesChanged}
                        ></merchello-collection-rules-builder>
                        ${this._fieldErrors.rules
                          ? html`<span class="field-error" role="alert">${this._fieldErrors.rules}</span>`
                          : nothing}
                        ${this._collection?.lastEvaluatedAtUtc
                          ? html`
                              <p class="last-evaluated">
                                ${localizeTerm(
                                  this,
                                  "merchelloCollections_lastEvaluated",
                                  "Last evaluated: %0%",
                                  formatDateTime(this._collection.lastEvaluatedAtUtc),
                                )}
                              </p>
                            `
                          : nothing}
                      </div>
                    `
                  : nothing}
              </uui-box>

              <!-- Products in Collection -->
              ${this._renderProductsSection()}
            </div>

            <div class="side-column">
              <!-- Collection Image -->
              <uui-box headline=${localizeTerm(this, "merchelloCollections_imageHeadline", "Collection image")}>
                ${this._form.imageMediaKey
                  ? html`
                      <div class="image-preview-wrap">
                        <umb-imaging-thumbnail
                          class="collection-image-thumb"
                          unique=${this._form.imageMediaKey}
                          width="320"
                          height="200"
                        ></umb-imaging-thumbnail>
                        ${this._canWrite
                          ? html`
                              <div class="image-actions">
                                <uui-button
                                  look="secondary"
                                  compact
                                  label=${localizeTerm(this, "merchelloCollections_changeImage", "Change image")}
                                  @click=${() => void this._openMediaPicker()}
                                >
                                  ${localizeTerm(this, "merchelloCollections_changeImage", "Change image")}
                                </uui-button>
                                <uui-button
                                  look="secondary"
                                  color="danger"
                                  compact
                                  label=${localizeTerm(this, "merchelloCollections_removeImage", "Remove image")}
                                  @click=${this._clearImage}
                                >
                                  ${localizeTerm(this, "merchelloCollections_removeImage", "Remove image")}
                                </uui-button>
                              </div>
                            `
                          : nothing}
                      </div>
                    `
                  : html`
                      <uui-button
                        class="media-placeholder-btn"
                        look="placeholder"
                        label=${localizeTerm(this, "merchelloCollections_selectImage", "Select image")}
                        ?disabled=${!this._canWrite}
                        @click=${() => void this._openMediaPicker()}
                      >
                        <uui-icon name="icon-picture"></uui-icon>
                        ${localizeTerm(this, "merchelloCollections_selectImage", "Select image")}
                      </uui-button>
                    `}
              </uui-box>

              <!-- SEO Settings -->
              <uui-box headline=${localizeTerm(this, "merchelloCollections_seoHeadline", "Search engine optimisation")}>
                <div class="form-stack">
                  <div class="serp-preview">
                    <div class="serp-title">
                      ${this._form.pageTitle.trim() || this._form.name.trim() || localizeTerm(this, "merchelloCollections_untitledCollection", "Untitled collection")}
                    </div>
                    <div class="serp-url">
                      /collections/${this._form.slug.trim() || generateCollectionSlugPreview(this._form.name) || "collection"}
                    </div>
                    <div class="serp-desc">
                      ${this._form.metaDescription.trim() ||
                        this._form.description.trim() ||
                        localizeTerm(
                          this,
                          "merchelloCollections_metaDescriptionPlaceholder",
                          "Summary displayed in search engine results (recommended 150-160 characters)",
                        )}
                    </div>
                  </div>

                  <uui-form-layout-item>
                    <div class="label-with-counter" slot="label">
                      <uui-label for="collection-page-title">
                        ${localizeTerm(this, "merchelloCollections_pageTitleLabel", "Page title")}
                      </uui-label>
                      <span class="char-counter ${this._form.pageTitle.length > 60 ? "over-recommended" : ""}">
                        ${this._form.pageTitle.length}/60
                      </span>
                    </div>
                    <uui-input
                      id="collection-page-title"
                      label=${localizeTerm(this, "merchelloCollections_pageTitleLabel", "Page title")}
                      placeholder=${this._form.name || localizeTerm(this, "merchelloCollections_pageTitlePlaceholder", "Optional SEO title")}
                      maxlength="200"
                      .value=${this._form.pageTitle}
                      ?disabled=${!this._canWrite}
                      @input=${(e: Event) => {
                        this._form = { ...this._form, pageTitle: (e.target as HTMLInputElement).value };
                      }}
                    ></uui-input>
                  </uui-form-layout-item>

                  <uui-form-layout-item>
                    <div class="label-with-counter" slot="label">
                      <uui-label for="collection-meta-description">
                        ${localizeTerm(this, "merchelloCollections_metaDescriptionLabel", "Meta description")}
                      </uui-label>
                      <span class="char-counter ${this._form.metaDescription.length > 160 ? "over-recommended" : ""}">
                        ${this._form.metaDescription.length}/160
                      </span>
                    </div>
                    <uui-textarea
                      id="collection-meta-description"
                      label=${localizeTerm(this, "merchelloCollections_metaDescriptionLabel", "Meta description")}
                      placeholder=${localizeTerm(
                        this,
                        "merchelloCollections_metaDescriptionPlaceholder",
                        "Summary displayed in search engine results (recommended 150-160 characters)",
                      )}
                      rows="3"
                      maxlength="500"
                      .value=${this._form.metaDescription}
                      ?disabled=${!this._canWrite}
                      @input=${(e: Event) => {
                        this._form = { ...this._form, metaDescription: (e.target as HTMLTextAreaElement).value };
                      }}
                    ></uui-textarea>
                  </uui-form-layout-item>

                  <uui-form-layout-item>
                    <uui-toggle
                      label=${localizeTerm(this, "merchelloCollections_noIndexLabel", "Hide from search engines (noindex)")}
                      .checked=${this._form.noIndex}
                      ?disabled=${!this._canWrite}
                      @change=${(e: Event) => {
                        this._form = { ...this._form, noIndex: (e.target as HTMLInputElement).checked };
                      }}
                    >
                      ${localizeTerm(this, "merchelloCollections_noIndexLabel", "Hide from search engines (noindex)")}
                    </uui-toggle>
                  </uui-form-layout-item>
                </div>
              </uui-box>

              <!-- Translations -->
              ${!this._isNew && this._collection?.id
                ? html`
                    <merchello-simple-translation-panel
                      entityType="collection"
                      .entityId=${this._collection.id}
                      .defaultName=${this._form.name}
                      .canWrite=${this._canWrite}
                    ></merchello-simple-translation-panel>
                  `
                : nothing}
            </div>
          </div>
        </div>

        ${showBody && (this._canWrite || (!this._isNew && this._canDelete))
          ? html`
              <umb-footer-layout slot="footer">
                ${!this._isNew && this._canDelete
                  ? html`
                      <uui-button
                        slot="actions"
                        look="secondary"
                        color="danger"
                        label=${localizeTerm(this, "merchelloCommon_delete", "Delete")}
                        ?disabled=${this._isDeleting || this._isSaving}
                        @click=${() => void this._handleDelete()}
                      >
                        ${this._isDeleting
                          ? localizeTerm(this, "merchelloCommon_deleting", "Deleting...")
                          : localizeTerm(this, "merchelloCommon_delete", "Delete")}
                      </uui-button>
                    `
                  : nothing}

                ${!this._isNew && this._isDirty && this._canWrite
                  ? html`
                      <uui-button
                        slot="actions"
                        look="secondary"
                        label=${localizeTerm(this, "merchelloCommon_discardChanges", "Discard changes")}
                        ?disabled=${this._isSaving}
                        @click=${this._handleDiscardChanges}
                      >
                        ${localizeTerm(this, "merchelloCommon_discardChanges", "Discard changes")}
                      </uui-button>
                    `
                  : nothing}

                ${this._canWrite
                  ? html`
                      <uui-button
                        slot="actions"
                        look="primary"
                        color="positive"
                        label=${saveLabel}
                        ?disabled=${this._isSaving || (!this._isNew && !this._isDirty)}
                        @click=${() => void this._handleSave()}
                      >
                        ${saveLabel}
                      </uui-button>
                    `
                  : nothing}
              </umb-footer-layout>
            `
          : nothing}
      </umb-body-layout>
    `;
  }

  static override readonly styles = css`
    :host {
      display: block;
      width: 100%;
      height: 100%;
    }

    .back-button {
      margin-inline-end: var(--uui-size-space-2);
    }

    #header {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-3);
      flex: 1;
      min-width: 0;
      padding: var(--uui-size-space-4) 0;
    }

    #header umb-icon {
      font-size: 24px;
      color: var(--uui-color-text-alt);
    }

    .headline {
      margin: 0;
      font-size: var(--uui-type-h4-size);
      font-weight: 700;
      overflow: hidden;
      text-overflow: ellipsis;
    }

    .loading-page,
    .loading-inline {
      display: flex;
      justify-content: center;
      padding: var(--uui-size-space-6);
    }

    .detail-container {
      padding: var(--uui-size-layout-1);
    }

    .detail-grid {
      display: grid;
      grid-template-columns: minmax(0, 2fr) minmax(280px, 1fr);
      gap: var(--uui-size-layout-1);
      align-items: start;
    }

    .main-column,
    .side-column {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-layout-1);
    }

    .form-stack {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-4);
    }

    uui-input,
    uui-textarea {
      width: 100%;
    }

    .field-hint,
    .section-hint,
    .reorder-hint,
    .last-evaluated {
      display: block;
      margin: var(--uui-size-space-2) 0 0 0;
      font-size: var(--uui-type-small-size);
      color: var(--uui-color-text-alt);
    }

    .reorder-hint {
      margin: 0 0 var(--uui-size-space-3) 0;
    }

    .field-error {
      display: block;
      margin-top: var(--uui-size-space-1);
      color: var(--uui-color-danger);
      font-size: var(--uui-type-small-size);
    }

    .error-banner {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-3);
      flex-wrap: wrap;
      padding: var(--uui-size-space-4);
      background: var(--uui-color-danger-standalone);
      color: var(--uui-color-danger-contrast);
      border-radius: var(--uui-border-radius);
    }

    .type-selector {
      display: grid;
      grid-template-columns: repeat(2, minmax(0, 1fr));
      gap: var(--uui-size-space-3);
    }

    .type-card {
      text-align: start;
      padding: var(--uui-size-space-3) var(--uui-size-space-4);
      border: 1px solid var(--uui-color-border);
      border-radius: var(--uui-border-radius);
      background: var(--uui-color-surface);
      color: var(--uui-color-text);
      font: inherit;
      cursor: pointer;
      transition: border-color 0.15s ease, background-color 0.15s ease;
    }

    .type-card:hover:not(:disabled) {
      background: var(--uui-color-surface-emphasis);
    }

    .type-card.selected {
      border-color: var(--uui-color-selected);
      background: color-mix(in srgb, var(--uui-color-selected) 8%, var(--uui-color-surface));
      box-shadow: inset 0 0 0 1px var(--uui-color-selected);
    }

    .type-card:focus-visible {
      outline: 2px solid var(--uui-color-focus);
      outline-offset: 2px;
    }

    .type-card:disabled {
      opacity: 0.65;
      cursor: not-allowed;
    }

    .type-change-notice {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
      margin-top: var(--uui-size-space-3);
      padding: var(--uui-size-space-2) var(--uui-size-space-3);
      border-radius: var(--uui-border-radius);
      border: 1px solid var(--uui-color-border);
      border-inline-start: 3px solid var(--uui-color-interactive);
      background: var(--uui-color-surface-alt);
      font-size: var(--uui-type-small-size);
      color: var(--uui-color-text);
    }

    .serp-preview {
      padding: var(--uui-size-space-3);
      border: 1px solid var(--uui-color-border);
      border-radius: var(--uui-border-radius);
      background: var(--uui-color-surface-alt);
      display: flex;
      flex-direction: column;
      gap: 2px;
    }

    .serp-title {
      font-size: 0.95rem;
      font-weight: 600;
      color: var(--uui-color-interactive);
      overflow: hidden;
      text-overflow: ellipsis;
      white-space: nowrap;
    }

    .serp-url {
      font-size: 0.78rem;
      color: var(--uui-color-positive-standalone);
      overflow: hidden;
      text-overflow: ellipsis;
      white-space: nowrap;
    }

    .serp-desc {
      font-size: 0.8rem;
      color: var(--uui-color-text-alt);
      display: -webkit-box;
      -webkit-line-clamp: 2;
      -webkit-box-orient: vertical;
      overflow: hidden;
    }

    .label-with-counter {
      display: flex;
      align-items: center;
      justify-content: space-between;
      gap: var(--uui-size-space-2);
      width: 100%;
    }

    .char-counter {
      font-size: 0.75rem;
      color: var(--uui-color-text-alt);
      font-variant-numeric: tabular-nums;
    }

    .char-counter.over-recommended {
      color: var(--merchello-color-warning-status-background, #8a6500);
      font-weight: 600;
    }

    .type-card-header {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
      margin-bottom: var(--uui-size-space-1);
    }

    .type-card p {
      margin: 0;
      font-size: var(--uui-type-small-size);
      color: var(--uui-color-text-alt);
      line-height: 1.4;
    }

    .rules-section {
      margin-top: var(--uui-size-space-4);
      padding-top: var(--uui-size-space-4);
      border-top: 1px solid var(--uui-color-divider);
    }

    .products-toolbar {
      display: flex;
      flex-wrap: wrap;
      align-items: flex-end;
      gap: var(--uui-size-space-3);
      margin-bottom: var(--uui-size-space-3);
    }

    .products-search {
      flex: 1 1 220px;
    }

    .sort-picker {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
    }

    .sort-picker uui-select {
      min-width: 210px;
    }

    .sortable-products-list {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-2);
    }

    .sortable-products-list[hidden] {
      display: none;
    }

    .sortable-product-row {
      display: flex;
      align-items: center;
      justify-content: space-between;
      gap: var(--uui-size-space-3);
      padding: var(--uui-size-space-3);
      background: var(--uui-color-surface);
      border: 1px solid var(--uui-color-border);
      border-radius: var(--uui-border-radius);
    }

    .sortable-product-row:hover {
      background: var(--uui-color-surface-emphasis);
    }

    .sortable-product-row.--umb-sorter-placeholder {
      visibility: hidden;
      position: relative;
    }

    .sortable-product-row.--umb-sorter-placeholder::after {
      content: "";
      position: absolute;
      inset: 0;
      border: 2px dashed var(--uui-color-divider-emphasis);
      border-radius: var(--uui-border-radius);
      visibility: visible;
      background: var(--uui-color-surface-alt);
    }

    .product-row-main {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-3);
      min-width: 0;
      flex: 1;
    }

    .drag-handle {
      cursor: grab;
      color: var(--uui-color-text-alt);
      display: inline-flex;
      align-items: center;
      flex-shrink: 0;
    }

    .drag-handle:active {
      cursor: grabbing;
    }

    .order-index {
      display: inline-flex;
      align-items: center;
      justify-content: center;
      min-width: 24px;
      height: 24px;
      padding: 0 6px;
      border-radius: 999px;
      background: var(--uui-color-surface-alt);
      border: 1px solid var(--uui-color-border);
      color: var(--uui-color-text-alt);
      font-size: 0.75rem;
      font-weight: 600;
      font-variant-numeric: tabular-nums;
      flex-shrink: 0;
    }

    .product-thumb {
      width: 40px;
      height: 40px;
      border-radius: var(--uui-border-radius);
      background: var(--uui-color-surface-alt);
      border: 1px solid var(--uui-color-border);
      display: flex;
      align-items: center;
      justify-content: center;
      overflow: hidden;
      flex-shrink: 0;
      color: var(--uui-color-text-alt);
    }

    .product-thumb img {
      width: 100%;
      height: 100%;
      object-fit: cover;
    }

    .product-info {
      display: flex;
      flex-direction: column;
      gap: 2px;
      min-width: 0;
    }

    .product-title-line {
      display: flex;
      align-items: center;
      flex-wrap: wrap;
      gap: var(--uui-size-space-2);
    }

    .product-link {
      color: var(--uui-color-interactive);
      font-weight: 600;
      text-decoration: none;
    }

    .product-link:hover {
      text-decoration: underline;
    }

    .product-subline {
      display: flex;
      flex-wrap: wrap;
      gap: var(--uui-size-space-1);
      font-size: var(--uui-type-small-size);
      color: var(--uui-color-text-alt);
    }

    .status-badge {
      display: inline-flex;
      align-items: center;
      padding: 1px 8px;
      border-radius: 999px;
      font-size: 0.7rem;
      font-weight: 600;
    }

    .status-badge.active {
      background: var(--uui-color-positive-standalone);
      color: var(--uui-color-positive-contrast);
    }

    .status-badge.draft {
      background: var(--merchello-color-warning-status-background, #8a6500);
      color: #ffffff;
    }

    .status-badge.archived,
    .status-badge.out-of-stock {
      background: var(--uui-color-surface-alt);
      color: var(--uui-color-text-alt);
      border: 1px solid var(--uui-color-border);
    }

    .product-row-actions {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
      flex-shrink: 0;
    }

    .move-buttons {
      display: inline-flex;
      gap: 2px;
    }

    .pagination-bar {
      display: flex;
      align-items: center;
      justify-content: center;
      gap: var(--uui-size-space-3);
      margin-top: var(--uui-size-space-4);
    }

    .page-indicator {
      font-size: var(--uui-type-small-size);
      color: var(--uui-color-text-alt);
    }

    .image-preview-wrap {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-3);
    }

    .collection-image-thumb {
      width: 100%;
      max-height: 200px;
      border-radius: var(--uui-border-radius);
      overflow: hidden;
      border: 1px solid var(--uui-color-border);
    }

    .image-actions {
      display: flex;
      gap: var(--uui-size-space-2);
      flex-wrap: wrap;
    }

    .media-placeholder-btn {
      width: 100%;
      min-height: 110px;
    }

    @media (max-width: 1024px) {
      .detail-grid {
        grid-template-columns: 1fr;
      }
    }

    @media (max-width: 640px) {
      .type-selector {
        grid-template-columns: 1fr;
      }
    }
  `;
}

export default MerchelloCollectionDetailElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-collection-detail": MerchelloCollectionDetailElement;
  }
}
