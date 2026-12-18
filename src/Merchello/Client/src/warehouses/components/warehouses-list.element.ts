import { LitElement, html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import { UMB_MODAL_MANAGER_CONTEXT, UMB_CONFIRM_MODAL } from "@umbraco-cms/backoffice/modal";
import type { UmbModalManagerContext } from "@umbraco-cms/backoffice/modal";
import type { WarehouseListDto } from "@warehouses/types/warehouses.types.js";
import { MerchelloApi } from "@api/merchello-api.js";
import {
  getWarehouseDetailHref,
  getWarehouseCreateHref,
  navigateToWarehouseDetail,
} from "@shared/utils/navigation.js";
import { badgeStyles } from "@shared/styles/badge.styles.js";
import { collectionLayoutStyles } from "@shared/styles/collection-layout.styles.js";
import { merchelloTableStyles } from "@shared/styles/table.styles.js";
import "@shared/components/merchello-empty-state.element.js";
import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import { MerchelloPermissionsController } from "@permissions/controllers/permissions.controller.js";
import { MERCHELLO_STORE_CHANGED_EVENT } from "@stores/services/active-store.store.js";
import { localizeTerm } from "@localization/utils/localize.js";

@customElement("merchello-warehouses-list")
export class MerchelloWarehousesListElement extends UmbElementMixin(LitElement) {
  @state() private _warehouses: WarehouseListDto[] = [];
  @state() private _isLoading = true;
  @state() private _errorMessage: string | null = null;
  @state() private _isDeleting: string | null = null;

  #notificationContext?: UmbNotificationContext;
  #modalManager?: UmbModalManagerContext;
  #permissions = new MerchelloPermissionsController(this);
  #isConnected = false;
  #onStoreChanged = (): void => {
    if (this.#isConnected) void this._loadWarehouses();
  };

  constructor() {
    super();
    this.consumeContext(UMB_NOTIFICATION_CONTEXT, (context) => {
      this.#notificationContext = context;
    });
    this.consumeContext(UMB_MODAL_MANAGER_CONTEXT, (context) => {
      this.#modalManager = context;
    });
  }

  override connectedCallback(): void {
    super.connectedCallback();
    this.#isConnected = true;
    window.addEventListener(MERCHELLO_STORE_CHANGED_EVENT, this.#onStoreChanged);
    this._loadWarehouses();
  }

  override disconnectedCallback(): void {
    window.removeEventListener(MERCHELLO_STORE_CHANGED_EVENT, this.#onStoreChanged);
    super.disconnectedCallback();
    this.#isConnected = false;
  }

  private async _loadWarehouses(): Promise<void> {
    this._isLoading = true;
    this._errorMessage = null;

    const { data, error } = await MerchelloApi.getWarehousesList();

    if (!this.#isConnected) return;

    if (error) {
      this._errorMessage = error.message;
      this._isLoading = false;
      return;
    }

    if (data) {
      this._warehouses = data;
    }

    this._isLoading = false;
  }

  private async _handleDelete(e: Event, warehouse: WarehouseListDto): Promise<void> {
    e.preventDefault();
    e.stopPropagation();

    const warehouseName =
      warehouse.name || localizeTerm(this, "merchelloWarehouses_unnamed", "Unnamed");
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

    this._isDeleting = warehouse.id;

    const { error } = await MerchelloApi.deleteWarehouse(warehouse.id);

    if (!this.#isConnected) return;

    this._isDeleting = null;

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
    this._loadWarehouses();
  }

  private _renderLoadingState(): unknown {
    return html`
      <div class="loading" role="status" aria-live="polite">
        <uui-loader></uui-loader>
        <span>${localizeTerm(this, "merchelloWarehouses_loadingWarehouses", "Loading warehouses...")}</span>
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
          label=${localizeTerm(this, "merchelloWarehouses_retryLoadingWarehouses", "Retry loading warehouses")}
          @click=${() => this._loadWarehouses()}>
          ${localizeTerm(this, "merchelloCommon_retry", "Retry")}
        </uui-button>
      </div>
    `;
  }

  private _renderEmptyState(): unknown {
    const canWriteSettings = this.#permissions.has(MERCHELLO_PERMISSIONS.settingsWrite);
    return html`
      <merchello-empty-state
        icon="icon-store"
        headline=${localizeTerm(this, "merchelloWarehouses_noWarehousesHeadline", "No warehouses configured")}
        message=${localizeTerm(
          this,
          "merchelloWarehouses_noWarehousesMessage",
          "Add your first warehouse to start fulfilling orders from different locations.",
        )}>
        ${canWriteSettings
          ? html`
              <uui-button
                slot="action"
                href=${getWarehouseCreateHref()}
                look="primary"
                color="positive"
                label=${localizeTerm(this, "merchelloWarehouses_addWarehouse", "Add Warehouse")}>
                ${localizeTerm(this, "merchelloWarehouses_addWarehouse", "Add Warehouse")}
              </uui-button>
            `
          : nothing}
      </merchello-empty-state>
    `;
  }

  private _isAnchorClick(e: Event): boolean {
    return e.composedPath().some((el) => el instanceof HTMLElement && (el.tagName === "A" || el.tagName === "UUI-BUTTON"));
  }

  private _handleRowClick(e: Event, warehouse: WarehouseListDto): void {
    if (this._isAnchorClick(e)) return;
    navigateToWarehouseDetail(warehouse.id);
  }

  private _handleRowKeydown(e: KeyboardEvent, warehouse: WarehouseListDto): void {
    if (e.key !== "Enter" && e.key !== " ") return;
    if (this._isAnchorClick(e)) return;
    e.preventDefault();
    navigateToWarehouseDetail(warehouse.id);
  }

  private _renderWarningBadge(count: number, tooltip: string): unknown {
    if (count > 0) return nothing;
    return html`
      <span class="badge badge-warning" title="${tooltip}">
        <uui-icon name="icon-alert"></uui-icon>
      </span>
    `;
  }

  private _renderWarehouseRow(warehouse: WarehouseListDto): unknown {
    const isDeleting = this._isDeleting === warehouse.id;
    const canWriteSettings = this.#permissions.has(MERCHELLO_PERMISSIONS.settingsWrite);
    const warehouseLabel =
      warehouse.name || localizeTerm(this, "merchelloWarehouses_unnamedWarehouse", "Unnamed Warehouse");

    return html`
      <uui-table-row
        class="clickable"
        tabindex="0"
        @click=${(e: Event) => this._handleRowClick(e, warehouse)}
        @keydown=${(e: KeyboardEvent) => this._handleRowKeydown(e, warehouse)}>
        <uui-table-cell class="name-cell">
          <a href=${getWarehouseDetailHref(warehouse.id)} class="warehouse-link">
            <span class="warehouse-name">${warehouseLabel}</span>
            ${warehouse.code ? html`<span class="warehouse-code">${warehouse.code}</span>` : nothing}
            ${warehouse.allowLocalPickup
              ? html`<span class="badge badge-positive">${localizeTerm(this, "merchelloWarehouses_pickupBadge", "Pickup")}</span>`
              : nothing}
          </a>
        </uui-table-cell>
        <uui-table-cell>${warehouse.supplierName || "-"}</uui-table-cell>
        <uui-table-cell class="numeric-col">
          <span class="count-cell">
            ${warehouse.allowLocalPickup
              ? nothing
              : this._renderWarningBadge(
                  warehouse.serviceRegionCount,
                  localizeTerm(this, "merchelloWarehouses_noRegionsTooltip", "No shipping regions configured"),
                )}
            <span>${warehouse.serviceRegionCount}</span>
          </span>
        </uui-table-cell>
        <uui-table-cell class="numeric-col">
          <span class="count-cell">
            ${warehouse.allowLocalPickup
              ? nothing
              : this._renderWarningBadge(
                  warehouse.shippingOptionCount,
                  localizeTerm(this, "merchelloWarehouses_noOptionsTooltip", "No shipping methods configured"),
                )}
            <span>${warehouse.shippingOptionCount}</span>
          </span>
        </uui-table-cell>
        <uui-table-cell class="address-cell">${warehouse.addressSummary || "-"}</uui-table-cell>
        <uui-table-cell class="actions-col">
          <div class="actions-cell">
            <uui-button
              href=${getWarehouseDetailHref(warehouse.id)}
              look="secondary"
              compact
              label=${canWriteSettings
                ? localizeTerm(this, "merchelloWarehouses_editNamedItem", "Edit %0%", warehouseLabel)
                : localizeTerm(this, "merchelloWarehouses_viewNamedItem", "View %0%", warehouseLabel)}>
              <uui-icon name=${canWriteSettings ? "icon-edit" : "icon-eye"}></uui-icon>
            </uui-button>
            ${canWriteSettings
              ? html`
                  <uui-button
                    look="secondary"
                    color="danger"
                    compact
                    label=${localizeTerm(this, "merchelloWarehouses_deleteNamedItem", "Delete %0%", warehouseLabel)}
                    ?disabled=${isDeleting}
                    @click=${(e: Event) => this._handleDelete(e, warehouse)}>
                    <uui-icon name="${isDeleting ? "icon-hourglass" : "icon-trash"}"></uui-icon>
                  </uui-button>
                `
              : nothing}
          </div>
        </uui-table-cell>
      </uui-table-row>
    `;
  }

  private _renderWarehousesTable(): unknown {
    return html`
      <div class="table-container">
        <uui-table class="warehouse-table merchello-table">
          <uui-table-head>
            <uui-table-head-cell>${localizeTerm(this, "merchelloWarehouses_warehouse", "Warehouse")}</uui-table-head-cell>
            <uui-table-head-cell>${localizeTerm(this, "merchelloSuppliers_supplier", "Supplier")}</uui-table-head-cell>
            <uui-table-head-cell class="numeric-col">${localizeTerm(this, "merchelloWarehouses_regions", "Regions")}</uui-table-head-cell>
            <uui-table-head-cell class="numeric-col">${localizeTerm(this, "merchelloWarehouses_options", "Options")}</uui-table-head-cell>
            <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_address", "Address")}</uui-table-head-cell>
            <uui-table-head-cell class="actions-col">${localizeTerm(this, "merchelloCommon_actions", "Actions")}</uui-table-head-cell>
          </uui-table-head>
          ${this._warehouses.map((w) => this._renderWarehouseRow(w))}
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
    if (this._warehouses.length === 0) {
      return this._renderEmptyState();
    }
    return this._renderWarehousesTable();
  }

  override render() {
    return html`
      <umb-body-layout header-fit-height main-no-padding>
        <div class="warehouses-container layout-container">
          ${this.#permissions.has(MERCHELLO_PERMISSIONS.settingsWrite)
            ? html`
                <div class="filters">
                  <div class="filters-top">
                    <div class="header-actions">
                      <uui-button
                        href=${getWarehouseCreateHref()}
                        look="primary"
                        color="positive"
                        label=${localizeTerm(this, "merchelloWarehouses_addWarehouse", "Add Warehouse")}>
                        ${localizeTerm(this, "merchelloWarehouses_addWarehouse", "Add Warehouse")}
                      </uui-button>
                    </div>
                  </div>
                </div>
              `
            : nothing}

          <!-- Info Banner -->
          <div class="info-banner">
            <uui-icon name="icon-info"></uui-icon>
            <span>${localizeTerm(this, "merchelloWarehouses_infoBanner", "Warehouses define your shipping origins. Configure service regions to specify where each warehouse can ship to, then add shipping options with costs.")}</span>
          </div>

          <!-- Content -->
          ${this._renderContent()}
        </div>
      </umb-body-layout>
    `;
  }

  static override readonly styles = [
    badgeStyles,
    collectionLayoutStyles,
    merchelloTableStyles,
    css`
      :host {
        display: block;
        height: 100%;
        background: var(--uui-color-background);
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
        color: var(--uui-color-text-alt);
      }

      .info-banner uui-icon {
        flex-shrink: 0;
        color: var(--uui-color-interactive);
      }

      .table-container {
        background: var(--uui-color-surface);
        border: 1px solid var(--uui-color-border);
        border-radius: var(--uui-border-radius);
        overflow-x: auto;
      }

      .warehouse-table {
        width: 100%;
      }

      .name-cell {
        min-width: 200px;
      }

      .warehouse-link {
        display: flex;
        flex-direction: column;
        align-items: flex-start;
        gap: var(--uui-size-space-1);
        text-decoration: none;
        color: inherit;
      }

      .warehouse-link:hover .warehouse-name {
        text-decoration: underline;
      }

      .warehouse-name {
        font-weight: 500;
        color: var(--uui-color-interactive);
      }

      .warehouse-code {
        font-size: 0.75rem;
        color: var(--uui-color-text-alt);
      }

      .count-cell {
        display: inline-flex;
        align-items: center;
        gap: var(--uui-size-space-2);
      }

      .badge-warning {
        display: inline-flex;
        align-items: center;
        justify-content: center;
        padding: 2px;
        background: var(--merchello-color-warning-status-background, #8a6500);
        color: #fff;
        border-radius: 50%;
      }

      .badge-warning uui-icon {
        font-size: 0.75rem;
      }

      .address-cell {
        color: var(--uui-color-text-alt);
        font-size: 0.875rem;
      }

      .actions-header {
        text-align: end;
      }

      .actions-cell {
        display: inline-flex;
        gap: var(--uui-size-space-1);
        justify-content: flex-end;
      }

      .loading {
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-2);
        align-items: center;
        justify-content: center;
        padding: var(--uui-size-space-6);
      }

      .loading span {
        color: var(--uui-color-text-alt);
        font-size: 0.875rem;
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

export default MerchelloWarehousesListElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-warehouses-list": MerchelloWarehousesListElement;
  }
}
