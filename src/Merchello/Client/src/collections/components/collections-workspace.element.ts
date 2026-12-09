import { LitElement, html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { UMB_MODAL_MANAGER_CONTEXT, UMB_CONFIRM_MODAL } from "@umbraco-cms/backoffice/modal";
import type { UmbModalManagerContext } from "@umbraco-cms/backoffice/modal";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import type { ProductCollectionDto } from '@products/types/product.types.js';
import { MerchelloApi } from "@api/merchello-api.js";
import { MERCHELLO_COLLECTION_MODAL } from "@collections/modals/collection-modal.token.js";
import "@shared/components/merchello-empty-state.element.js";
import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import { MerchelloPermissionsController } from "@permissions/controllers/permissions.controller.js";
import { collectionLayoutStyles } from "@shared/styles/collection-layout.styles.js";
import { localizeTerm } from "@localization/utils/localize.js";

@customElement("merchello-collections-workspace")
export class MerchelloCollectionsWorkspaceElement extends UmbElementMixin(LitElement) {
  @state() private _collections: ProductCollectionDto[] = [];
  @state() private _isLoading = true;
  @state() private _errorMessage: string | null = null;
  @state() private _isDeletingCollectionId: string | null = null;
  @state() private _searchTerm: string = "";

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

  override connectedCallback(): void {
    super.connectedCallback();
    this.#isConnected = true;
    this._loadCollections();
  }

  override disconnectedCallback(): void {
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
    const sortedCollections = [...this._collections].sort((a, b) => a.name.localeCompare(b.name));
    if (!this._searchTerm.trim()) {
      return sortedCollections;
    }

    const term = this._searchTerm.toLowerCase().trim();
    return sortedCollections.filter((collection) =>
      collection.name.toLowerCase().includes(term),
    );
  }

  private _handleSearchInput(event: Event): void {
    this._searchTerm = (event.target as HTMLInputElement).value;
  }

  private _handleSearchClear(): void {
    this._searchTerm = "";
  }

  private async _handleAddCollection(): Promise<void> {
    const modal = this.#modalManager?.open(this, MERCHELLO_COLLECTION_MODAL, {
      data: {},
    });

    const result = await modal?.onSubmit().catch(() => undefined);
    if (!this.#isConnected) return;

    if (result?.isCreated) {
      this.#notificationContext?.peek("positive", {
        data: {
          headline: localizeTerm(this, "merchelloCollections_createdHeadline", "Collection created"),
          message: localizeTerm(this, "merchelloCollections_createdMessage", "The collection has been created."),
        },
      });
      await this._loadCollections(false);
    }
  }

  private async _handleEditCollection(collection: ProductCollectionDto): Promise<void> {
    const modal = this.#modalManager?.open(this, MERCHELLO_COLLECTION_MODAL, {
      data: { collection },
    });

    const result = await modal?.onSubmit().catch(() => undefined);
    if (!this.#isConnected) return;

    if (result?.isUpdated) {
      this.#notificationContext?.peek("positive", {
        data: {
          headline: localizeTerm(this, "merchelloCollections_updatedHeadline", "Collection updated"),
          message: localizeTerm(this, "merchelloCollections_updatedMessage", "The collection has been updated."),
        },
      });
      await this._loadCollections(false);
    }
  }

  private async _handleDelete(event: Event, collection: ProductCollectionDto): Promise<void> {
    event.preventDefault();
    event.stopPropagation();

    const content = collection.productCount > 0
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
    await this._loadCollections(false);
  }

  private _handleRowKeydown(event: KeyboardEvent, collection: ProductCollectionDto): void {
    if (event.key !== "Enter" && event.key !== " ") {
      return;
    }
    event.preventDefault();
    this._handleEditCollection(collection);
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
            @click=${() => this._loadCollections()}>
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
          "Create collections to organise and group your products.",
        )}>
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
        )}>
        <uui-button
          slot="actions"
          look="secondary"
          label=${localizeTerm(this, "merchelloCollections_clearSearch", "Clear search")}
          @click=${this._handleSearchClear}>
          ${localizeTerm(this, "merchelloCollections_clearSearch", "Clear search")}
        </uui-button>
      </merchello-empty-state>
    `;
  }

  private _renderCollectionsTable(): unknown {
    const filteredCollections = this._filteredCollections;
    const canWriteCatalog = this.#permissions.has(MERCHELLO_PERMISSIONS.catalogWrite);
    const canDeleteCatalog = this.#permissions.has(MERCHELLO_PERMISSIONS.catalogDelete);
    const hasRowActions = canWriteCatalog || canDeleteCatalog;

    return html`
      <uui-box class="table-box">
        <div class="table-scroll">
          <uui-table class="collection-table">
            <uui-table-head>
              <uui-table-head-cell>
                ${localizeTerm(this, "merchelloCollections_columnCollection", "Collection")}
              </uui-table-head-cell>
              <uui-table-head-cell class="numeric-col">
                ${localizeTerm(this, "merchello_products", "Products")}
              </uui-table-head-cell>
              ${hasRowActions
                ? html`<uui-table-head-cell class="actions-col">
                    ${localizeTerm(this, "merchelloCommon_actions", "Actions")}
                  </uui-table-head-cell>`
                : nothing}
            </uui-table-head>
            ${filteredCollections.map((collection) =>
              this._renderCollectionRow(collection, canWriteCatalog, canDeleteCatalog)
            )}
          </uui-table>
        </div>
      </uui-box>
    `;
  }

  private _renderCollectionRow(
    collection: ProductCollectionDto,
    canWriteCatalog: boolean,
    canDeleteCatalog: boolean
  ): unknown {
    const isDeleting = this._isDeletingCollectionId === collection.id;
    const hasRowActions = canWriteCatalog || canDeleteCatalog;

    return html`
      <uui-table-row
        class=${canWriteCatalog ? "clickable" : ""}
        tabindex=${canWriteCatalog ? "0" : "-1"}
        @click=${canWriteCatalog ? () => this._handleEditCollection(collection) : nothing}
        @keydown=${canWriteCatalog ? (event: KeyboardEvent) => this._handleRowKeydown(event, collection) : nothing}>
        <uui-table-cell>
          <span class="collection-name">${collection.name}</span>
        </uui-table-cell>
        <uui-table-cell class="numeric-col">${collection.productCount}</uui-table-cell>
        ${hasRowActions
          ? html`
              <uui-table-cell class="actions-col">
                <div class="actions-cell">
                  ${canWriteCatalog
                    ? html`
                        <uui-button
                          look="secondary"
                          compact
                          label=${localizeTerm(
                            this,
                            "merchelloCollections_editCollectionAria",
                            "Edit collection %0%",
                            collection.name,
                          )}
                          @click=${(event: Event) => {
                            event.stopPropagation();
                            this._handleEditCollection(collection);
                          }}>
                          ${localizeTerm(this, "merchelloCommon_edit", "Edit")}
                        </uui-button>
                      `
                    : nothing}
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
                          @click=${(event: Event) => this._handleDelete(event, collection)}>
                          ${isDeleting
                            ? localizeTerm(this, "merchelloCommon_deleting", "Deleting...")
                            : localizeTerm(this, "merchelloCommon_delete", "Delete")}
                        </uui-button>
                      `
                    : nothing}
                </div>
              </uui-table-cell>
            `
          : nothing}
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
    const showSearch = this._collections.length > 0 && !this._isLoading;

    return html`
      <umb-body-layout header-fit-height main-no-padding>
        <div class="collections-container layout-container">
          <div class="filters">
            <div class="filters-top">
              ${showSearch
                ? html`
                    <div class="search-box">
                      <uui-input
                        id="search-input"
                        type="search"
                        label=${localizeTerm(this, "merchelloCollections_searchPlaceholder", "Search collections")}
                        placeholder=${localizeTerm(this, "merchelloCollections_searchPlaceholder", "Search collections")}
                        .value=${this._searchTerm}
                        @input=${this._handleSearchInput}>
                        <uui-icon name="icon-search" slot="prepend"></uui-icon>
                        ${this._searchTerm
                          ? html`
                              <uui-button
                                slot="append"
                                compact
                                look="secondary"
                                label=${localizeTerm(this, "merchelloCollections_clearSearch", "Clear search")}
                                @click=${this._handleSearchClear}>
                                <uui-icon name="icon-wrong"></uui-icon>
                              </uui-button>
                            `
                          : nothing}
                      </uui-input>
                    </div>
                  `
                : nothing}
              ${this.#permissions.has(MERCHELLO_PERMISSIONS.catalogWrite)
                ? html`
                    <div class="header-actions">
                      <uui-button
                        look="primary"
                        color="positive"
                        label=${localizeTerm(this, "merchelloCollections_addCollection", "Add collection")}
                        @click=${this._handleAddCollection}>
                        ${localizeTerm(this, "merchelloCollections_addCollection", "Add collection")}
                      </uui-button>
                    </div>
                  `
                : nothing}
            </div>
          </div>

          <uui-box>
            <div class="helper-banner">
              <uui-icon name="icon-info"></uui-icon>
              <p class="helper-text">
                ${localizeTerm(
                  this,
                  "merchelloCollections_helperBanner",
                  "Collections group products for merchandising, filtering, and storefront browsing.",
                )}
              </p>
            </div>
          </uui-box>

          ${this._renderContent()}
        </div>
      </umb-body-layout>
    `;
  }

  static override readonly styles = [
    collectionLayoutStyles,
    css`
      :host {
        display: block;
        height: 100%;
        background: var(--uui-color-background);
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

      .table-box {
        --uui-box-default-padding: 0;
        overflow: hidden;
      }

      .table-scroll {
        overflow-x: auto;
      }

      .collection-table {
        width: 100%;
      }

      uui-table-row.clickable {
        cursor: pointer;
      }

      uui-table-row.clickable:hover,
      uui-table-row.clickable:focus-visible {
        background: var(--uui-color-surface-emphasis);
        outline: none;
      }

      .collection-name {
        color: var(--uui-color-interactive);
        font-weight: 600;
      }

      .numeric-col {
        text-align: right;
      }

      .actions-col {
        text-align: right;
        white-space: nowrap;
      }

      .actions-cell {
        display: inline-flex;
        gap: var(--uui-size-space-2);
        justify-content: flex-end;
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
