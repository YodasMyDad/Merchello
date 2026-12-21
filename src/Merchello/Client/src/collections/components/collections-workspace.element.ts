import { LitElement, html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { UMB_MODAL_MANAGER_CONTEXT, UMB_CONFIRM_MODAL } from "@umbraco-cms/backoffice/modal";
import type { UmbModalManagerContext } from "@umbraco-cms/backoffice/modal";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import "@umbraco-cms/backoffice/imaging";
import type { CollectionType, ProductCollectionDto } from "@products/types/product.types.js";
import { MerchelloApi } from "@api/merchello-api.js";
import { getCollectionSortOrderKey } from "@collections/utils/collection-rules.utils.js";
import {
  getCollectionCreateHref,
  getCollectionDetailHref,
  navigateToCollectionDetail,
} from "@shared/utils/navigation.js";
import "@shared/components/merchello-empty-state.element.js";
import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import { MerchelloPermissionsController } from "@permissions/controllers/permissions.controller.js";
import { MERCHELLO_STORE_CHANGED_EVENT } from "@stores/services/active-store.store.js";
import { collectionLayoutStyles } from "@shared/styles/collection-layout.styles.js";
import { merchelloTableStyles } from "@shared/styles/table.styles.js";
import { formatNumber } from "@shared/utils/formatting.js";
import { localizeTerm } from "@localization/utils/localize.js";

type CollectionTypeFilter = "All" | CollectionType;
type CollectionSortColumn = "name" | "products";
type SortDirection = "asc" | "desc";

@customElement("merchello-collections-workspace")
export class MerchelloCollectionsWorkspaceElement extends UmbElementMixin(LitElement) {
  @state() private _collections: ProductCollectionDto[] = [];
  @state() private _isLoading = true;
  @state() private _errorMessage: string | null = null;
  @state() private _isDeletingCollectionId: string | null = null;
  @state() private _searchTerm: string = "";
  @state() private _typeFilter: CollectionTypeFilter = "All";
  @state() private _sortColumn: CollectionSortColumn = "name";
  @state() private _sortDirection: SortDirection = "asc";

  #modalManager?: UmbModalManagerContext;
  #notificationContext?: UmbNotificationContext;
  #permissions = new MerchelloPermissionsController(this);
  #isConnected = false;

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
    void this._loadCollections(false);
  };

  override connectedCallback(): void {
    super.connectedCallback();
    this.#isConnected = true;
    window.addEventListener(MERCHELLO_STORE_CHANGED_EVENT, this.#handleStoreChanged);
    void this._loadCollections();
  }

  override disconnectedCallback(): void {
    window.removeEventListener(MERCHELLO_STORE_CHANGED_EVENT, this.#handleStoreChanged);
    super.disconnectedCallback();
    this.#isConnected = false;
  }

  private async _loadCollections(showLoading = true): Promise<void> {
    if (showLoading) {
      this._isLoading = true;
    }
    this._errorMessage = null;

    const { data, error } = await MerchelloApi.getProductCollections();

    if (!this.#isConnected) return;

    if (error) {
      this._errorMessage = error.message;
      this._isLoading = false;
      return;
    }

    this._collections = data ?? [];
    this._isLoading = false;
  }

  private get _filteredCollections(): ProductCollectionDto[] {
    const filtered = this._collections.filter((collection) => {
      if (this._typeFilter !== "All") {
        const type = collection.collectionType ?? "Manual";
        if (type !== this._typeFilter) {
          return false;
        }
      }

      if (!this._searchTerm.trim()) {
        return true;
      }

      const term = this._searchTerm.toLowerCase().trim();
      return (
        collection.name.toLowerCase().includes(term) ||
        (collection.slug ?? "").toLowerCase().includes(term)
      );
    });

    const dir = this._sortDirection === "asc" ? 1 : -1;
    return [...filtered].sort((a, b) => {
      if (this._sortColumn === "products") {
        const delta = (a.productCount - b.productCount) * dir;
        return delta !== 0 ? delta : a.name.localeCompare(b.name);
      }
      return a.name.localeCompare(b.name) * dir;
    });
  }

  private _handleSort(column: CollectionSortColumn): void {
    if (this._sortColumn === column) {
      this._sortDirection = this._sortDirection === "asc" ? "desc" : "asc";
    } else {
      this._sortColumn = column;
      this._sortDirection = column === "products" ? "desc" : "asc";
    }
  }

  private _handleSearchInput(event: Event): void {
    this._searchTerm = (event.target as HTMLInputElement).value;
  }

  private _handleSearchClear(): void {
    this._searchTerm = "";
  }

  private _handleClearAllFilters(): void {
    this._searchTerm = "";
    this._typeFilter = "All";
  }

  private _handleTypeFilterChange(event: Event): void {
    this._typeFilter = (event.target as HTMLSelectElement).value as CollectionTypeFilter;
  }

  private _isAnchorClick(event: Event): boolean {
    const path = event.composedPath();
    return path.some(
      (node) =>
        node instanceof HTMLElement &&
        (node.tagName === "A" || node.tagName === "BUTTON" || node.tagName === "UUI-BUTTON"),
    );
  }

  private _handleRowClick(event: Event, collection: ProductCollectionDto): void {
    if (this._isAnchorClick(event)) return;
    navigateToCollectionDetail(collection.id);
  }

  private _handleRowKeydown(event: KeyboardEvent, collection: ProductCollectionDto): void {
    if (event.key !== "Enter" && event.key !== " ") {
      return;
    }
    if (this._isAnchorClick(event)) return;
    event.preventDefault();
    navigateToCollectionDetail(collection.id);
  }

  private async _handleDelete(event: Event, collection: ProductCollectionDto): Promise<void> {
    event.preventDefault();
    event.stopPropagation();

    const content =
      collection.productCount > 0
        ? collection.productCount === 1
          ? localizeTerm(
              this,
              "merchelloCollections_deleteConfirmAssignedSingular",
              'Delete "%0%"? It is currently assigned to %1% product and will be removed from that product. This action cannot be undone.',
              collection.name,
              collection.productCount,
            )
          : localizeTerm(
              this,
              "merchelloCollections_deleteConfirmAssignedPlural",
              'Delete "%0%"? It is currently assigned to %1% products and will be removed from those products. This action cannot be undone.',
              collection.name,
              collection.productCount,
            )
        : localizeTerm(
            this,
            "merchelloCollections_deleteConfirm",
            'Delete "%0%"? This action cannot be undone.',
            collection.name,
          );

    const modalContext = this.#modalManager?.open(this, UMB_CONFIRM_MODAL, {
      data: {
        headline: localizeTerm(this, "merchelloCollections_deleteHeadline", "Delete collection"),
        content,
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

    this._isDeletingCollectionId = collection.id;

    const { error } = await MerchelloApi.deleteProductCollection(collection.id);

    if (!this.#isConnected) return;

    this._isDeletingCollectionId = null;

    if (error) {
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(this, "merchelloCollections_deleteFailedHeadline", "Delete failed"),
          message:
            error.message ||
            localizeTerm(this, "merchelloCollections_deleteFailedMessage", "Could not delete collection."),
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
    await this._loadCollections(false);
  }

  private _renderLoadingState(): unknown {
    return html`<div class="loading"><uui-loader></uui-loader></div>`;
  }

  private _renderErrorState(): unknown {
    return html`
      <uui-box>
        <div class="error-banner" role="alert">
          <uui-icon name="icon-alert"></uui-icon>
          <span>${this._errorMessage}</span>
          <uui-button
            look="secondary"
            label=${localizeTerm(this, "merchelloCommon_retry", "Retry")}
            @click=${() => void this._loadCollections()}
          >
            ${localizeTerm(this, "merchelloCommon_retry", "Retry")}
          </uui-button>
        </div>
      </uui-box>
    `;
  }

  private _renderEmptyState(): unknown {
    return html`
      <merchello-empty-state
        icon="icon-tag"
        headline=${localizeTerm(this, "merchelloCollections_emptyHeadline", "No collections yet")}
        message=${localizeTerm(
          this,
          "merchelloCollections_emptyMessage",
          "Create manual or automated collections to organise and merchandise your products.",
        )}
      >
        ${this.#permissions.has(MERCHELLO_PERMISSIONS.catalogWrite)
          ? html`
              <uui-button
                slot="actions"
                look="primary"
                color="positive"
                href=${getCollectionCreateHref()}
                label=${localizeTerm(this, "merchelloCollections_addCollection", "Add collection")}
              >
                ${localizeTerm(this, "merchelloCollections_addCollection", "Add collection")}
              </uui-button>
            `
          : nothing}
      </merchello-empty-state>
    `;
  }

  private _renderNoResultsState(): unknown {
    return html`
      <merchello-empty-state
        icon="icon-search"
        headline=${localizeTerm(this, "merchelloCollections_noMatchHeadline", "No matching collections")}
        message=${localizeTerm(
          this,
          "merchelloCollections_noMatchMessage",
          "Try a different search term or clear the current filter.",
        )}
      >
        <uui-button
          slot="actions"
          look="secondary"
          label=${localizeTerm(this, "merchelloCommon_clearFilters", "Clear filters")}
          @click=${this._handleClearAllFilters}
        >
          ${localizeTerm(this, "merchelloCommon_clearFilters", "Clear filters")}
        </uui-button>
      </merchello-empty-state>
    `;
  }

  private _renderCollectionsTable(): unknown {
    const filteredCollections = this._filteredCollections;
    const canWriteCatalog = this.#permissions.has(MERCHELLO_PERMISSIONS.catalogWrite);
    const canDeleteCatalog = this.#permissions.has(MERCHELLO_PERMISSIONS.catalogDelete);
    const hasActiveFilter = Boolean(this._searchTerm.trim()) || this._typeFilter !== "All";

    return html`
      ${hasActiveFilter
        ? html`
            <div class="results-summary">
              <span>
                ${localizeTerm(
                  this,
                  "merchelloCollections_showingFiltered",
                  "Showing %0% of %1% collections",
                  formatNumber(filteredCollections.length, 0),
                  formatNumber(this._collections.length, 0),
                )}
              </span>
              <uui-button
                compact
                look="secondary"
                label=${localizeTerm(this, "merchelloCommon_clearFilters", "Clear filters")}
                @click=${this._handleClearAllFilters}
              >
                ${localizeTerm(this, "merchelloCommon_clearFilters", "Clear filters")}
              </uui-button>
            </div>
          `
        : nothing}
      <div class="table-container">
        <uui-table class="collection-table">
          <uui-table-head>
            <uui-table-head-cell aria-sort=${this._sortColumn === "name" ? (this._sortDirection === "asc" ? "ascending" : "descending") : "none"}>
              <button type="button" class="sort-header-btn" @click=${() => this._handleSort("name")}>
                ${localizeTerm(this, "merchelloCollections_columnCollection", "Collection")}
                <uui-icon name=${this._sortColumn === "name" ? (this._sortDirection === "asc" ? "icon-arrow-up" : "icon-arrow-down") : "icon-navigation-vertical"}></uui-icon>
              </button>
            </uui-table-head-cell>
            <uui-table-head-cell>
              ${localizeTerm(this, "merchelloCollections_columnType", "Type")}
            </uui-table-head-cell>
            <uui-table-head-cell>
              ${localizeTerm(this, "merchelloCollections_columnDefaultSort", "Default sort")}
            </uui-table-head-cell>
            <uui-table-head-cell class="numeric-col" aria-sort=${this._sortColumn === "products" ? (this._sortDirection === "asc" ? "ascending" : "descending") : "none"}>
              <button type="button" class="sort-header-btn numeric" @click=${() => this._handleSort("products")}>
                ${localizeTerm(this, "merchello_products", "Products")}
                <uui-icon name=${this._sortColumn === "products" ? (this._sortDirection === "asc" ? "icon-arrow-up" : "icon-arrow-down") : "icon-navigation-vertical"}></uui-icon>
              </button>
            </uui-table-head-cell>
            <uui-table-head-cell class="actions-col">
              ${localizeTerm(this, "merchelloCommon_actions", "Actions")}
            </uui-table-head-cell>
          </uui-table-head>
          ${filteredCollections.map((collection) =>
            this._renderCollectionRow(collection, canWriteCatalog, canDeleteCatalog),
          )}
        </uui-table>
      </div>
    `;
  }

  private _renderCollectionRow(
    collection: ProductCollectionDto,
    canWriteCatalog: boolean,
    canDeleteCatalog: boolean,
  ): unknown {
    const isDeleting = this._isDeletingCollectionId === collection.id;
    const isAutomated = collection.collectionType === "Automated";
    const sortInfo = getCollectionSortOrderKey(collection.defaultSortOrder ?? "Featured");
    const detailHref = getCollectionDetailHref(collection.id);

    return html`
      <uui-table-row
        class="clickable"
        tabindex="0"
        @click=${(e: Event) => this._handleRowClick(e, collection)}
        @keydown=${(e: KeyboardEvent) => this._handleRowKeydown(e, collection)}
      >
        <uui-table-cell>
          <div class="collection-cell">
            <div class="collection-thumb">
              ${collection.imageMediaKey
                ? html`<umb-imaging-thumbnail unique=${collection.imageMediaKey} width="40" height="40"></umb-imaging-thumbnail>`
                : html`<uui-icon name=${isAutomated ? "icon-wand" : "icon-folder"}></uui-icon>`}
            </div>
            <div class="collection-meta">
              <a class="collection-name" href=${detailHref}>${collection.name}</a>
              ${collection.slug
                ? html`<span class="collection-slug">/${collection.slug}</span>`
                : nothing}
            </div>
          </div>
        </uui-table-cell>

        <uui-table-cell>
          ${isAutomated
            ? html`
                <uui-tag look="secondary" color="positive">
                  ${localizeTerm(
                    this,
                    "merchelloCollections_typeAutomatedWithCount",
                    "Automated (%0%)",
                    String(collection.ruleCount ?? 0),
                  )}
                </uui-tag>
              `
            : html`
                <uui-tag look="secondary">
                  ${localizeTerm(this, "merchelloCollections_typeManual", "Manual")}
                </uui-tag>
              `}
        </uui-table-cell>

        <uui-table-cell>
          <span class="sort-label">${localizeTerm(this, sortInfo.key, sortInfo.fallback)}</span>
        </uui-table-cell>

        <uui-table-cell class="numeric-col">${formatNumber(collection.productCount, 0)}</uui-table-cell>

        <uui-table-cell class="actions-col">
          <div class="actions-cell">
            <uui-button
              look="secondary"
              compact
              href=${detailHref}
              label=${localizeTerm(
                this,
                "merchelloCollections_editCollectionAria",
                "Edit collection %0%",
                collection.name,
              )}
            >
              ${canWriteCatalog
                ? localizeTerm(this, "merchelloCommon_edit", "Edit")
                : localizeTerm(this, "merchelloCommon_view", "View")}
            </uui-button>
            ${canDeleteCatalog
              ? html`
                  <uui-button
                    look="secondary"
                    color="danger"
                    compact
                    label=${localizeTerm(
                      this,
                      "merchelloCollections_deleteCollectionAria",
                      "Delete collection %0%",
                      collection.name,
                    )}
                    ?disabled=${isDeleting}
                    @click=${(event: Event) => void this._handleDelete(event, collection)}
                  >
                    ${isDeleting
                      ? localizeTerm(this, "merchelloCommon_deleting", "Deleting...")
                      : localizeTerm(this, "merchelloCommon_delete", "Delete")}
                  </uui-button>
                `
              : nothing}
          </div>
        </uui-table-cell>
      </uui-table-row>
    `;
  }

  private _renderContent(): unknown {
    if (this._isLoading) {
      return this._renderLoadingState();
    }
    if (this._errorMessage) {
      return this._renderErrorState();
    }
    if (this._collections.length === 0) {
      return this._renderEmptyState();
    }
    if (this._filteredCollections.length === 0) {
      return this._renderNoResultsState();
    }
    return this._renderCollectionsTable();
  }

  override render() {
    const showFilters = this._collections.length > 0 && !this._isLoading;
    const typeFilterOptions = [
      {
        name: localizeTerm(this, "merchelloCollections_filterAllTypes", "All types"),
        value: "All",
        selected: this._typeFilter === "All",
      },
      {
        name: localizeTerm(this, "merchelloCollections_typeManual", "Manual"),
        value: "Manual",
        selected: this._typeFilter === "Manual",
      },
      {
        name: localizeTerm(this, "merchelloCollections_typeAutomated", "Automated (Smart)"),
        value: "Automated",
        selected: this._typeFilter === "Automated",
      },
    ];

    return html`
      <umb-body-layout header-fit-height main-no-padding>
        <div class="collections-container layout-container">
          <div class="filters">
            <div class="filters-top">
              ${showFilters
                ? html`
                    <div class="search-box">
                      <uui-input
                        id="search-input"
                        type="search"
                        label=${localizeTerm(this, "merchelloCollections_searchPlaceholder", "Search collections")}
                        placeholder=${localizeTerm(this, "merchelloCollections_searchPlaceholder", "Search collections")}
                        .value=${this._searchTerm}
                        @input=${this._handleSearchInput}
                      >
                        <uui-icon name="icon-search" slot="prepend"></uui-icon>
                        ${this._searchTerm
                          ? html`
                              <uui-button
                                slot="append"
                                compact
                                look="secondary"
                                label=${localizeTerm(this, "merchelloCollections_clearSearch", "Clear search")}
                                @click=${this._handleSearchClear}
                              >
                                <uui-icon name="icon-wrong"></uui-icon>
                              </uui-button>
                            `
                          : nothing}
                      </uui-input>
                    </div>

                    <uui-select
                      class="type-filter"
                      label=${localizeTerm(this, "merchelloCollections_columnType", "Type")}
                      .options=${typeFilterOptions}
                      @change=${this._handleTypeFilterChange}
                    ></uui-select>
                  `
                : nothing}
              ${this.#permissions.has(MERCHELLO_PERMISSIONS.catalogWrite)
                ? html`
                    <div class="header-actions">
                      <uui-button
                        look="primary"
                        color="positive"
                        href=${getCollectionCreateHref()}
                        label=${localizeTerm(this, "merchelloCollections_addCollection", "Add collection")}
                      >
                        ${localizeTerm(this, "merchelloCollections_addCollection", "Add collection")}
                      </uui-button>
                    </div>
                  `
                : nothing}
            </div>
          </div>

          ${this._collections.length === 0 && !this._isLoading && !this._errorMessage
            ? html`
                <uui-box>
                  <div class="helper-banner">
                    <uui-icon name="icon-info"></uui-icon>
                    <p class="helper-text">
                      ${localizeTerm(
                        this,
                        "merchelloCollections_helperBanner",
                        "Collections group products for merchandising, filtering, and storefront browsing. Create manual collections or rule-driven automated collections.",
                      )}
                    </p>
                  </div>
                </uui-box>
              `
            : nothing}

          ${this._renderContent()}
        </div>
      </umb-body-layout>
    `;
  }

  static override readonly styles = [
    collectionLayoutStyles,
    merchelloTableStyles,
    css`
      :host {
        display: block;
        height: 100%;
        background: var(--uui-color-background);
      }

      .type-filter {
        min-width: 170px;
      }

      .helper-banner {
        display: flex;
        align-items: center;
        gap: var(--uui-size-space-2);
        color: var(--uui-color-text-alt);
      }

      .helper-banner uui-icon {
        flex-shrink: 0;
        color: var(--uui-color-interactive);
      }

      .helper-text {
        margin: 0;
        color: var(--uui-color-text-alt);
      }

      .results-summary {
        display: flex;
        align-items: center;
        justify-content: space-between;
        gap: var(--uui-size-space-3);
        font-size: var(--uui-type-small-size);
        color: var(--uui-color-text-alt);
      }

      .sort-header-btn {
        display: inline-flex;
        align-items: center;
        gap: var(--uui-size-space-1);
        border: none;
        background: transparent;
        color: inherit;
        font: inherit;
        font-weight: inherit;
        cursor: pointer;
        padding: 0;
      }

      .sort-header-btn.numeric {
        justify-content: flex-end;
        width: 100%;
      }

      .sort-header-btn:focus-visible {
        outline: 2px solid var(--uui-color-focus);
        outline-offset: 2px;
        border-radius: var(--uui-border-radius);
      }

      .collection-table {
        width: 100%;
      }

      uui-table-row.clickable {
        cursor: pointer;
      }

      uui-table-row.clickable:hover {
        background: var(--uui-color-surface-emphasis);
      }

      .collection-cell {
        display: flex;
        align-items: center;
        gap: var(--uui-size-space-3);
      }

      .collection-thumb {
        width: 36px;
        height: 36px;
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

      .collection-meta {
        display: flex;
        flex-direction: column;
        gap: 2px;
        min-width: 0;
      }

      .collection-name {
        color: var(--uui-color-interactive);
        font-weight: 600;
        text-decoration: none;
      }

      .collection-name:hover {
        text-decoration: underline;
      }

      .collection-slug {
        font-size: var(--uui-type-small-size);
        color: var(--uui-color-text-alt);
        font-family: monospace;
      }

      .sort-label {
        color: var(--uui-color-text-alt);
        font-size: var(--uui-type-small-size);
      }

      .loading {
        display: flex;
        justify-content: center;
        padding: var(--uui-size-space-6);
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
    `,
  ];
}

export default MerchelloCollectionsWorkspaceElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-collections-workspace": MerchelloCollectionsWorkspaceElement;
  }
}
