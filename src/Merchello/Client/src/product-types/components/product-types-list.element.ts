import { LitElement, html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { UMB_MODAL_MANAGER_CONTEXT, UMB_CONFIRM_MODAL } from "@umbraco-cms/backoffice/modal";
import type { UmbModalManagerContext } from "@umbraco-cms/backoffice/modal";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import type { ProductTypeDto } from "@product-types/types/product-types.types.js";
import { MerchelloApi } from "@api/merchello-api.js";
import { MERCHELLO_PRODUCT_TYPE_MODAL } from "@product-types/modals/product-type-modal.token.js";
import "@shared/components/merchello-empty-state.element.js";
import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import { MerchelloPermissionsController } from "@permissions/controllers/permissions.controller.js";
import { collectionLayoutStyles } from "@shared/styles/collection-layout.styles.js";
import { localizeTerm } from "@localization/utils/localize.js";

@customElement("merchello-product-types-list")
export class MerchelloProductTypesListElement extends UmbElementMixin(LitElement) {
  @state() private _productTypes: ProductTypeDto[] = [];
  @state() private _isLoading = true;
  @state() private _errorMessage: string | null = null;
  @state() private _deletingId: string | null = null;
  @state() private _searchTerm = "";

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
    this._loadProductTypes();
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    this.#isConnected = false;
  }

  private get _filteredProductTypes(): ProductTypeDto[] {
    const sorted = [...this._productTypes].sort((a, b) => a.name.localeCompare(b.name));
    const term = this._searchTerm.trim().toLowerCase();
    if (!term) {
      return sorted;
    }
    return sorted.filter((productType) =>
      [productType.name, productType.alias ?? ""].some((value) => value.toLowerCase().includes(term))
    );
  }

  private async _loadProductTypes(): Promise<void> {
    this._isLoading = true;
    this._errorMessage = null;

    const { data, error } = await MerchelloApi.getProductTypes();

    if (!this.#isConnected) return;

    if (error) {
      this._errorMessage = error.message;
      this._isLoading = false;
      return;
    }

    this._productTypes = data ?? [];
    this._isLoading = false;
  }

  private _handleSearchInput(event: Event): void {
    this._searchTerm = (event.target as HTMLInputElement).value;
  }

  private _handleSearchClear(): void {
    this._searchTerm = "";
  }

  private async _handleAddProductType(): Promise<void> {
    if (!this.#modalManager) return;

    const modal = this.#modalManager.open(this, MERCHELLO_PRODUCT_TYPE_MODAL, {
      data: {},
    });

    const result = await modal.onSubmit().catch(() => undefined);
    if (!this.#isConnected) return;

    if (result?.isCreated) {
      this.#notificationContext?.peek("positive", {
        data: {
          headline: localizeTerm(this, "merchelloProductTypes_createdHeadline", "Product type created"),
          message: localizeTerm(
            this,
            "merchelloProductTypes_createdMessage",
            '"%0%" has been created successfully',
            result.productType?.name ?? "",
          ),
        },
      });
      this._loadProductTypes();
    }
  }

  private async _handleEditProductType(productType: ProductTypeDto): Promise<void> {
    if (!this.#modalManager) return;

    const modal = this.#modalManager.open(this, MERCHELLO_PRODUCT_TYPE_MODAL, {
      data: { productType },
    });

    const result = await modal.onSubmit().catch(() => undefined);
    if (!this.#isConnected) return;

    if (result?.isUpdated) {
      this.#notificationContext?.peek("positive", {
        data: {
          headline: localizeTerm(this, "merchelloProductTypes_updatedHeadline", "Product type updated"),
          message: localizeTerm(
            this,
            "merchelloProductTypes_updatedMessage",
            '"%0%" has been updated successfully',
            result.productType?.name ?? "",
          ),
        },
      });
      this._loadProductTypes();
    }
  }

  private async _handleDeleteProductType(productType: ProductTypeDto): Promise<void> {
    if (!this.#modalManager) return;

    const modalContext = this.#modalManager.open(this, UMB_CONFIRM_MODAL, {
      data: {
        headline: localizeTerm(this, "merchelloProductTypes_deleteHeadline", "Delete product type"),
        content: localizeTerm(
          this,
          "merchelloProductTypes_deleteConfirm",
          'Delete "%0%" permanently. Product types assigned to products cannot be deleted.',
          productType.name,
        ),
        confirmLabel: localizeTerm(this, "merchelloCommon_delete", "Delete"),
        color: "danger",
      },
    });

    try {
      await modalContext.onSubmit();
    } catch {
      return;
    }

    if (!this.#isConnected) return;

    this._deletingId = productType.id;

    const { error } = await MerchelloApi.deleteProductType(productType.id);

    if (!this.#isConnected) return;

    this._deletingId = null;

    if (error) {
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(this, "merchelloProductTypes_deleteFailedHeadline", "Failed to delete product type"),
          message: error.message,
        },
      });
      return;
    }

    this.#notificationContext?.peek("positive", {
      data: {
        headline: localizeTerm(this, "merchelloProductTypes_deletedHeadline", "Product type deleted"),
        message: localizeTerm(this, "merchelloProductTypes_deletedMessage", '"%0%" was deleted', productType.name),
      },
    });
    this._loadProductTypes();
  }

  private _renderLoadingState(): unknown {
    return html`
      <div class="loading" role="status">
        <uui-loader></uui-loader>
      </div>
    `;
  }

  private _renderErrorState(): unknown {
    return html`
      <div class="error-banner" role="alert">
        <uui-icon name="icon-alert"></uui-icon>
        <span>${this._errorMessage}</span>
        <uui-button
          look="secondary"
          label=${localizeTerm(this, "merchelloCommon_retry", "Retry")}
          @click=${() => this._loadProductTypes()}>
          ${localizeTerm(this, "merchelloCommon_retry", "Retry")}
        </uui-button>
      </div>
    `;
  }

  private _renderEmptyState(): unknown {
    return html`
      <merchello-empty-state
        icon="icon-tags"
        headline=${localizeTerm(this, "merchelloProductTypes_emptyHeadline", "No product types configured")}
        message=${localizeTerm(
          this,
          "merchelloProductTypes_emptyMessage",
          "Create product types to classify products such as Physical, Digital, and Service.",
        )}>
      </merchello-empty-state>
    `;
  }

  private _renderNoSearchResults(): unknown {
    return html`
      <merchello-empty-state
        icon="icon-search"
        headline=${localizeTerm(this, "merchelloProductTypes_noMatchHeadline", "No product types found")}
        message=${localizeTerm(
          this,
          "merchelloProductTypes_noMatchMessage",
          'No product types match "%0%".',
          this._searchTerm.trim(),
        )}>
        <uui-button
          slot="actions"
          look="secondary"
          label=${localizeTerm(this, "merchelloProductTypes_clearSearch", "Clear search")}
          @click=${this._handleSearchClear}>
          ${localizeTerm(this, "merchelloProductTypes_clearSearch", "Clear search")}
        </uui-button>
      </merchello-empty-state>
    `;
  }

  private _renderProductTypeRow(
    productType: ProductTypeDto,
    canWriteCatalog: boolean,
    canDeleteCatalog: boolean
  ): unknown {
    const isDeleting = this._deletingId === productType.id;
    const alias = productType.alias?.trim()
      ? productType.alias
      : localizeTerm(this, "merchelloProductTypes_aliasNotSet", "Not set");
    const hasRowActions = canWriteCatalog || canDeleteCatalog;

    return html`
      <uui-table-row>
        <uui-table-cell>
          <div class="name-cell">
            <uui-icon name="icon-tag"></uui-icon>
            <span class="type-name">${productType.name}</span>
          </div>
        </uui-table-cell>
        <uui-table-cell>
          <span class="type-alias">${alias}</span>
        </uui-table-cell>
        ${hasRowActions
          ? html`
              <uui-table-cell class="actions-cell">
                ${canWriteCatalog
                  ? html`
                      <uui-button
                        look="secondary"
                        compact
                        label=${localizeTerm(this, "merchelloProductTypes_editAria", "Edit %0%", productType.name)}
                        @click=${() => this._handleEditProductType(productType)}>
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
                        label=${localizeTerm(this, "merchelloProductTypes_deleteAria", "Delete %0%", productType.name)}
                        ?disabled=${isDeleting}
                        @click=${() => this._handleDeleteProductType(productType)}>
                        ${isDeleting
                          ? localizeTerm(this, "merchelloCommon_deleting", "Deleting...")
                          : localizeTerm(this, "merchelloCommon_delete", "Delete")}
                      </uui-button>
                    `
                  : nothing}
              </uui-table-cell>
            `
          : nothing}
      </uui-table-row>
    `;
  }

  private _renderProductTypesTable(): unknown {
    const canWriteCatalog = this.#permissions.has(MERCHELLO_PERMISSIONS.catalogWrite);
    const canDeleteCatalog = this.#permissions.has(MERCHELLO_PERMISSIONS.catalogDelete);
    const hasRowActions = canWriteCatalog || canDeleteCatalog;

    return html`
      <uui-table class="product-types-table">
        <uui-table-head>
          <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_name", "Name")}</uui-table-head-cell>
          <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_alias", "Alias")}</uui-table-head-cell>
          ${hasRowActions
            ? html`<uui-table-head-cell class="actions-header">
                ${localizeTerm(this, "merchelloCommon_actions", "Actions")}
              </uui-table-head-cell>`
            : nothing}
        </uui-table-head>
        ${this._filteredProductTypes.map((productType) =>
          this._renderProductTypeRow(productType, canWriteCatalog, canDeleteCatalog)
        )}
      </uui-table>
    `;
  }

  private _renderContent(): unknown {
    if (this._isLoading) {
      return this._renderLoadingState();
    }

    if (this._errorMessage) {
      return this._renderErrorState();
    }

    if (this._productTypes.length === 0) {
      return this._renderEmptyState();
    }

    if (this._filteredProductTypes.length === 0) {
      return this._renderNoSearchResults();
    }

    return this._renderProductTypesTable();
  }

  override render() {
    const totalCount = this._productTypes.length;

    return html`
      <umb-body-layout header-fit-height main-no-padding>
        <div class="container layout-container">
          <div class="filters">
            <div class="filters-top">
              <div class="search-box">
                <uui-input
                  type="search"
                  label=${localizeTerm(this, "merchelloProductTypes_searchLabel", "Search product types")}
                  placeholder=${localizeTerm(this, "merchelloProductTypes_searchPlaceholder", "Search by name or alias")}
                  .value=${this._searchTerm}
                  @input=${this._handleSearchInput}>
                  <uui-icon name="icon-search" slot="prepend"></uui-icon>
                  ${this._searchTerm
                    ? html`
                        <uui-button
                          slot="append"
                          compact
                          look="secondary"
                          label=${localizeTerm(this, "merchelloProductTypes_clearSearch", "Clear search")}
                          @click=${this._handleSearchClear}>
                          <uui-icon name="icon-wrong"></uui-icon>
                        </uui-button>
                      `
                    : ""}
                </uui-input>
              </div>
              ${this.#permissions.has(MERCHELLO_PERMISSIONS.catalogWrite)
                ? html`
                    <div class="header-actions">
                      <uui-button
                        look="primary"
                        color="positive"
                        label=${localizeTerm(this, "merchelloProductTypes_addProductType", "Add product type")}
                        @click=${this._handleAddProductType}>
                        ${localizeTerm(this, "merchelloProductTypes_addProductType", "Add product type")}
                      </uui-button>
                    </div>
                  `
                : nothing}
            </div>
          </div>

          <uui-box>
            <div class="intro">
              <uui-icon name="icon-info"></uui-icon>
              <span>
                ${localizeTerm(
                  this,
                  "merchelloProductTypes_introBanner",
                  "Product types classify products for reporting, filtering, and merchandising rules. Keep names clear and consistent across your catalogue.",
                )}
              </span>
            </div>
          </uui-box>

          <uui-box>
            <div class="table-header">
              <h4>${localizeTerm(this, "merchello_productTypes", "Product Types")}</h4>
              <span>${localizeTerm(this, "merchelloProductTypes_totalCount", "%0% total", totalCount)}</span>
            </div>
            ${this._renderContent()}
          </uui-box>
        </div>
      </umb-body-layout>
    `;
  }

  static override readonly styles = css`
    ${collectionLayoutStyles}

    :host {
      display: block;
      height: 100%;
      background: var(--uui-color-background);
    }

    .search-box {
      max-width: 520px;
    }

    .intro {
      display: flex;
      align-items: flex-start;
      gap: var(--uui-size-space-3);
      color: var(--uui-color-text-alt);
    }

    .intro uui-icon {
      color: var(--uui-color-interactive);
      flex-shrink: 0;
    }

    .table-header {
      display: flex;
      align-items: center;
      justify-content: space-between;
      gap: var(--uui-size-space-3);
      margin-bottom: var(--uui-size-space-3);
    }

    .table-header h4 {
      margin: 0;
      font-size: var(--uui-type-h5-size);
      font-weight: var(--uui-font-weight-bold, 700);
    }

    .table-header span {
      color: var(--uui-color-text-alt);
      font-size: var(--uui-type-small-size);
    }

    .product-types-table {
      width: 100%;
    }

    .name-cell {
      align-items: center;
      display: flex;
      gap: var(--uui-size-space-2);
    }

    .name-cell uui-icon {
      color: var(--uui-color-interactive);
    }

    .type-name {
      font-weight: 600;
    }

    .type-alias {
      color: var(--uui-color-text-alt);
      font-family: var(--uui-font-monospace);
      font-size: var(--uui-type-small-size);
    }

    .actions-cell {
      display: flex;
      gap: var(--uui-size-space-2);
      justify-content: flex-end;
      flex-wrap: wrap;
    }

    .actions-header {
      text-align: right;
      width: 220px;
    }

    .loading {
      display: flex;
      justify-content: center;
      padding: var(--uui-size-space-6);
    }

    .error-banner {
      align-items: center;
      background: var(--uui-color-danger-standalone);
      border-radius: var(--uui-border-radius);
      color: var(--uui-color-danger-contrast);
      display: flex;
      flex-wrap: wrap;
      gap: var(--uui-size-space-3);
      padding: var(--uui-size-space-3);
    }

    .error-banner span {
      flex: 1;
    }
  `;
}

export default MerchelloProductTypesListElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-product-types-list": MerchelloProductTypesListElement;
  }
}
