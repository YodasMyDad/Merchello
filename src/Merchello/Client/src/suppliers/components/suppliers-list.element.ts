import { LitElement, html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { UMB_MODAL_MANAGER_CONTEXT, UMB_CONFIRM_MODAL } from "@umbraco-cms/backoffice/modal";
import type { UmbModalManagerContext } from "@umbraco-cms/backoffice/modal";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import type { SupplierListItemDto } from "@suppliers/types/suppliers.types.js";
import { MerchelloApi } from "@api/merchello-api.js";
import { MERCHELLO_SUPPLIER_MODAL } from "@suppliers/modals/supplier-modal.token.js";
import "@shared/components/merchello-empty-state.element.js";
import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import { MerchelloPermissionsController } from "@permissions/controllers/permissions.controller.js";
import { collectionLayoutStyles } from "@shared/styles/collection-layout.styles.js";
import { localizeTerm } from "@localization/utils/localize.js";

@customElement("merchello-suppliers-list")
export class MerchelloSuppliersListElement extends UmbElementMixin(LitElement) {
  @state() private _suppliers: SupplierListItemDto[] = [];
  @state() private _isLoading = true;
  @state() private _errorMessage: string | null = null;
  @state() private _isDeleting: string | null = null;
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
    this._loadSuppliers();
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    this.#isConnected = false;
  }

  private async _loadSuppliers(): Promise<void> {
    this._isLoading = true;
    this._errorMessage = null;

    const { data, error } = await MerchelloApi.getSuppliers();

    if (!this.#isConnected) return;

    if (error) {
      this._errorMessage = error.message;
      this._isLoading = false;
      return;
    }

    if (data) {
      this._suppliers = data;
    }

    this._isLoading = false;
  }

  private async _handleAddSupplier(): Promise<void> {
    const modal = this.#modalManager?.open(this, MERCHELLO_SUPPLIER_MODAL, {
      data: {},
    });

    const result = await modal?.onSubmit().catch(() => undefined);
    if (!this.#isConnected) return;
    if (result?.isCreated) {
      this._loadSuppliers();
    }
  }

  private async _handleEditSupplier(supplier: SupplierListItemDto): Promise<void> {
    const modal = this.#modalManager?.open(this, MERCHELLO_SUPPLIER_MODAL, {
      data: { supplier },
    });

    const result = await modal?.onSubmit().catch(() => undefined);
    if (!this.#isConnected) return;
    if (result?.isUpdated) {
      this._loadSuppliers();
    }
  }

  private async _handleDelete(e: Event, supplier: SupplierListItemDto): Promise<void> {
    e.preventDefault();
    e.stopPropagation();

    const modalContext = this.#modalManager?.open(this, UMB_CONFIRM_MODAL, {
      data: {
        headline: localizeTerm(this, "merchelloSuppliers_deleteSupplierHeadline", "Delete Supplier"),
        content: localizeTerm(
          this,
          "merchelloSuppliers_deleteSupplierConfirm",
          'Deleting "%0%" removes its association from linked warehouses.',
          supplier.name,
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

    this._isDeleting = supplier.id;

    const { error } = await MerchelloApi.deleteSupplier(supplier.id);

    if (!this.#isConnected) return;

    this._isDeleting = null;

    if (error) {
      this._errorMessage = localizeTerm(
        this,
        "merchelloSuppliers_failedToDeleteSupplierDetail",
        "Failed to delete supplier: %0%",
        error.message,
      );
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(this, "merchelloCommon_failedToDelete", "Failed to delete"),
          message:
            error.message ||
            localizeTerm(this, "merchelloSuppliers_couldNotDeleteSupplier", "Could not delete supplier"),
        },
      });
      return;
    }

    this.#notificationContext?.peek("positive", {
      data: {
        headline: localizeTerm(this, "merchelloSuppliers_supplierDeletedHeadline", "Supplier deleted"),
        message: localizeTerm(
          this,
          "merchelloSuppliers_supplierDeletedMessage",
          "The supplier has been deleted successfully",
        ),
      },
    });
    this._loadSuppliers();
  }

  private get _sortedSuppliers(): SupplierListItemDto[] {
    return [...this._suppliers].sort((a, b) => a.name.localeCompare(b.name));
  }

  private get _filteredSuppliers(): SupplierListItemDto[] {
    const normalizedSearch = this._searchTerm.trim().toLowerCase();
    if (!normalizedSearch) {
      return this._sortedSuppliers;
    }

    return this._sortedSuppliers.filter((supplier) =>
      [supplier.name, supplier.code ?? ""].some((value) =>
        value.toLowerCase().includes(normalizedSearch)
      )
    );
  }

  private _handleSearchInput(event: Event): void {
    this._searchTerm = (event.target as HTMLInputElement).value;
  }

  private _handleSearchClear(): void {
    this._searchTerm = "";
  }

  private _handleRowKeydown(event: KeyboardEvent, supplier: SupplierListItemDto): void {
    if (event.key !== "Enter" && event.key !== " ") {
      return;
    }

    event.preventDefault();
    this._handleEditSupplier(supplier);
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
          label=${localizeTerm(this, "merchelloSuppliers_retryLoadingSuppliers", "Retry loading suppliers")}
          @click=${() => this._loadSuppliers()}>
          ${localizeTerm(this, "merchelloCommon_retry", "Retry")}
        </uui-button>
      </div>
    `;
  }

  private _renderEmptyState(): unknown {
    return html`
      <merchello-empty-state
        icon="icon-truck"
        headline=${localizeTerm(this, "merchelloSuppliers_noSuppliersHeadline", "No suppliers configured")}
        message=${localizeTerm(
          this,
          "merchelloSuppliers_noSuppliersMessage",
          "Add suppliers to track where your inventory comes from and link them to warehouses.",
        )}>
      </merchello-empty-state>
    `;
  }

  private _renderNoSearchResultsState(): unknown {
    return html`
      <merchello-empty-state
        icon="icon-search"
        headline=${localizeTerm(this, "merchelloSuppliers_noSuppliersFound", "No suppliers found")}
        message=${localizeTerm(
          this,
          "merchelloSuppliers_noSuppliersMatchQuery",
          'No suppliers match "%0%".',
          this._searchTerm.trim(),
        )}>
        <uui-button
          slot="actions"
          look="secondary"
          label=${localizeTerm(this, "merchelloSuppliers_clearSearch", "Clear Search")}
          @click=${this._handleSearchClear}>
          ${localizeTerm(this, "merchelloSuppliers_clearSearch", "Clear Search")}
        </uui-button>
      </merchello-empty-state>
    `;
  }

  private _renderSupplierRow(supplier: SupplierListItemDto, canWriteSettings: boolean): unknown {
    const isDeleting = this._isDeleting === supplier.id;

    return html`
      <uui-table-row
        class=${canWriteSettings ? "clickable" : ""}
        tabindex=${canWriteSettings ? "0" : "-1"}
        @click=${canWriteSettings ? () => this._handleEditSupplier(supplier) : nothing}
        @keydown=${canWriteSettings ? (event: KeyboardEvent) => this._handleRowKeydown(event, supplier) : nothing}>
        <uui-table-cell>
          <div class="supplier-info">
            <span class="supplier-name">${supplier.name}</span>
            ${supplier.code ? html`<span class="supplier-code">${supplier.code}</span>` : nothing}
          </div>
        </uui-table-cell>
        <uui-table-cell>${supplier.warehouseCount}</uui-table-cell>
        ${canWriteSettings
          ? html`
              <uui-table-cell>
                <div class="actions-cell">
                  <uui-button
                    look="secondary"
                    compact
                    label=${localizeTerm(this, "merchelloSuppliers_editNamedItem", "Edit %0%", supplier.name)}
                    @click=${(e: Event) => {
                      e.stopPropagation();
                      this._handleEditSupplier(supplier);
                    }}>
                    <uui-icon name="icon-edit"></uui-icon>
                  </uui-button>
                  <uui-button
                    look="secondary"
                    color="danger"
                    compact
                    label=${localizeTerm(this, "merchelloSuppliers_deleteNamedItem", "Delete %0%", supplier.name)}
                    ?disabled=${isDeleting}
                    @click=${(e: Event) => this._handleDelete(e, supplier)}>
                    <uui-icon name="${isDeleting ? "icon-hourglass" : "icon-trash"}"></uui-icon>
                  </uui-button>
                </div>
              </uui-table-cell>
            `
          : nothing}
      </uui-table-row>
    `;
  }

  private _renderSuppliersTable(): unknown {
    const canWriteSettings = this.#permissions.has(MERCHELLO_PERMISSIONS.settingsWrite);

    return html`
      <div class="table-container">
        <uui-table class="supplier-table">
          <uui-table-head>
            <uui-table-head-cell>${localizeTerm(this, "merchelloSuppliers_supplier", "Supplier")}</uui-table-head-cell>
            <uui-table-head-cell>${localizeTerm(this, "merchello_warehouses", "Warehouses")}</uui-table-head-cell>
            ${canWriteSettings
              ? html`<uui-table-head-cell class="actions-header">${localizeTerm(this, "merchelloCommon_actions", "Actions")}</uui-table-head-cell>`
              : nothing}
          </uui-table-head>
          ${this._filteredSuppliers.map((supplier) => this._renderSupplierRow(supplier, canWriteSettings))}
        </uui-table>
      </div>
    `;
  }

  private _renderContent(): unknown {
    if (this._isLoading) {
      return this._renderLoadingState();
    }
    if (this._errorMessage) {
      return this._renderErrorState();
    }
    if (this._suppliers.length === 0) {
      return this._renderEmptyState();
    }
    if (this._filteredSuppliers.length === 0) {
      return this._renderNoSearchResultsState();
    }
    return this._renderSuppliersTable();
  }

  override render() {
    const supplierCount = this._suppliers.length;
    const filteredCount = this._filteredSuppliers.length;

    return html`
      <umb-body-layout header-fit-height main-no-padding>
        <div class="suppliers-container layout-container">
          <div class="filters">
            <div class="filters-top">
              <div class="search-box">
                <uui-input
                  type="search"
                  label=${localizeTerm(this, "merchelloSuppliers_searchSuppliers", "Search suppliers")}
                  placeholder=${localizeTerm(this, "merchelloSuppliers_searchSuppliersPlaceholder", "Search by supplier name or code")}
                  .value=${this._searchTerm}
                  @input=${this._handleSearchInput}>
                  <uui-icon name="icon-search" slot="prepend"></uui-icon>
                  ${this._searchTerm
                    ? html`
                        <uui-button
                          slot="append"
                          compact
                          look="secondary"
                          label=${localizeTerm(this, "merchelloSuppliers_clearSupplierSearch", "Clear supplier search")}
                          @click=${this._handleSearchClear}>
                          <uui-icon name="icon-wrong"></uui-icon>
                        </uui-button>
                      `
                    : nothing}
                </uui-input>
              </div>
              <span class="results-summary">
                ${this._isLoading
                  ? localizeTerm(this, "merchelloSuppliers_loadingSuppliers", "Loading suppliers...")
                  : supplierCount === 1
                    ? localizeTerm(this, "merchelloSuppliers_countOfTotalSingular", "%0% of %1% supplier", filteredCount, supplierCount)
                    : localizeTerm(this, "merchelloSuppliers_countOfTotalPlural", "%0% of %1% suppliers", filteredCount, supplierCount)}
              </span>
              ${this.#permissions.has(MERCHELLO_PERMISSIONS.settingsWrite)
                ? html`
                    <div class="header-actions">
                      <uui-button
                        look="primary"
                        color="positive"
                        label=${localizeTerm(this, "merchelloSuppliers_addSupplier", "Add Supplier")}
                        @click=${this._handleAddSupplier}>
                        ${localizeTerm(this, "merchelloSuppliers_addSupplier", "Add Supplier")}
                      </uui-button>
                    </div>
                  `
                : nothing}
            </div>
          </div>

          <uui-box>
            <div class="header-content">
              <div class="header-copy">
                <h2>${localizeTerm(this, "merchello_suppliers", "Suppliers")}</h2>
                <p>
                  ${localizeTerm(
                    this,
                    "merchelloSuppliers_introDescription",
                    "Suppliers represent the companies or sources that provide your inventory. Link suppliers to warehouses to track where your stock comes from.",
                  )}
                </p>
              </div>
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

      .header-content {
        display: block;
      }

      .header-copy h2 {
        margin: 0 0 var(--uui-size-space-2) 0;
        font-size: 1.125rem;
      }

      .header-copy p {
        margin: 0;
        color: var(--uui-color-text-alt);
      }

      .search-box {
        max-width: 420px;
      }

      .results-summary {
        color: var(--uui-color-text-alt);
        font-size: 0.8125rem;
        align-self: center;
      }

      .table-container {
        overflow-x: auto;
      }

      .supplier-table {
        width: 100%;
      }

      uui-table-head-cell,
      uui-table-cell {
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

      .supplier-info {
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-1);
      }

      .supplier-name {
        font-weight: 500;
        color: var(--uui-color-interactive);
      }

      .supplier-code {
        font-size: 0.75rem;
        color: var(--uui-color-text-alt);
      }

      .actions-header {
        text-align: right;
      }

      .actions-cell {
        display: flex;
        gap: var(--uui-size-space-1);
        justify-content: flex-end;
      }

      .loading {
        display: flex;
        justify-content: center;
        padding: var(--uui-size-space-6);
      }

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

      .error-banner span {
        flex: 1;
      }
    `,
  ];
}

export default MerchelloSuppliersListElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-suppliers-list": MerchelloSuppliersListElement;
  }
}
