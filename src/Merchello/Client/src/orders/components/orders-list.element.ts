import { LitElement, html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { UMB_MODAL_MANAGER_CONTEXT, UMB_CONFIRM_MODAL } from "@umbraco-cms/backoffice/modal";
import type { UmbModalManagerContext } from "@umbraco-cms/backoffice/modal";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import {
  DocumentTemplateType,
  type OrderListItemDto,
  type OrderStatsDto,
  type OrderListParams,
  type OrderColumnKey,
  type OrderSortBy,
  type OrderSortDir,
  type OrderSortChangeEventDetail,
  type DocumentTemplateDto,
} from "@orders/types/order.types.js";
import { triggerBlobDownload } from "@shared/utils/file-download.js";
import { MerchelloApi } from "@api/merchello-api.js";
import { getStoreSettings } from "@api/store-settings.js";
import type { PaginationState, PageChangeEventDetail } from "@shared/types/pagination.types.js";
import "@shared/components/pagination.element.js";
import "@shared/components/merchello-empty-state.element.js";
import "@orders/components/order-table.element.js";
import type { OrderSelectionChangeEventDetail } from "@orders/components/order-table.element.js";
import type { OrderClickEventDetail } from "@orders/components/order-table.element.js";
import { MERCHELLO_EXPORT_MODAL } from "@orders/modals/export-modal.token.js";
import { MERCHELLO_CREATE_ORDER_MODAL } from "@orders/modals/create-order-modal.token.js";
import { MERCHELLO_EDIT_ORDER_MODAL } from "@orders/modals/edit-order-modal.token.js";
import { getOutstandingListHref, navigateToOrderDetail } from "@shared/utils/navigation.js";
import { formatCurrency, formatNumber } from "@shared/utils/formatting.js";
import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import { MerchelloPermissionsController } from "@permissions/controllers/permissions.controller.js";
import { collectionLayoutStyles } from "@shared/styles/collection-layout.styles.js";
import {
  ALL_STORES_TOKEN,
  getActiveStoreId,
  MERCHELLO_STORE_CHANGED_EVENT,
} from "@stores/services/active-store.store.js";
import "@extensions/components/merchello-extension-slots.element.js";
import { localizeTerm } from "@localization/utils/localize.js";

type OrderListTab = "all" | "readyToShip" | "unfulfilled" | "unpaid" | "cancelled";

const VALID_TABS = new Set<OrderListTab>(["all", "readyToShip", "unfulfilled", "unpaid", "cancelled"]);
const VALID_SORT_BY = new Set<OrderSortBy>(["date", "total", "customer", "invoiceNumber"]);

@customElement("merchello-orders-list")
export class MerchelloOrdersListElement extends UmbElementMixin(LitElement) {
  @state() private _orders: OrderListItemDto[] = [];
  @state() private _isLoading = true;
  @state() private _errorMessage: string | null = null;
  @state() private _page: number = 1;
  @state() private _pageSize: number = 50;
  @state() private _totalItems: number = 0;
  @state() private _totalPages: number = 0;
  @state() private _activeTab: OrderListTab = "all";
  @state() private _selectedOrders: Set<string> = new Set();
  @state() private _stats: OrderStatsDto | null = null;
  @state() private _isLoadingStats = true;
  @state() private _searchTerm: string = "";
  @state() private _pendingSearchTerm: string = "";
  @state() private _sortBy: OrderSortBy = "date";
  @state() private _sortDir: OrderSortDir = "desc";
  @state() private _isDeleting: boolean = false;
  @state() private _printTemplates: DocumentTemplateDto[] = [];
  @state() private _exportTemplates: DocumentTemplateDto[] = [];
  @state() private _selectedPrintAlias = "invoice-pdf";
  @state() private _selectedExportAlias = "orders-csv";
  @state() private _isPrintingBatch = false;
  @state() private _isExportingBatch = false;

  private _searchDebounceTimer: ReturnType<typeof setTimeout> | null = null;
  #modalManager?: UmbModalManagerContext;
  #notificationContext?: UmbNotificationContext;
  #permissions = new MerchelloPermissionsController(this);
  #isConnected = false;
  #loadRequestId = 0;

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
    this._selectedOrders = new Set();
    this._page = 1;
    void this._initializeAndLoad();
    void this._loadDocumentTemplates();
  };

  override connectedCallback(): void {
    super.connectedCallback();
    this.#isConnected = true;
    window.addEventListener(MERCHELLO_STORE_CHANGED_EVENT, this.#handleStoreChanged);
    this._readStateFromUrl();
    this._initializeAndLoad();
    void this._loadDocumentTemplates();
  }

  private async _loadDocumentTemplates(): Promise<void> {
    const { data } = await MerchelloApi.getDocumentTemplates();
    if (!data) return;
    const enabled = data.filter((t) => t.isEnabled);
    this._printTemplates = enabled.filter((t) => t.templateType === DocumentTemplateType.Print);
    this._exportTemplates = enabled.filter((t) => t.templateType === DocumentTemplateType.Export);
    if (this._printTemplates.length > 0) {
      this._selectedPrintAlias = (this._printTemplates.find((t) => t.isDefault) ?? this._printTemplates[0]).alias;
    }
    if (this._exportTemplates.length > 0) {
      this._selectedExportAlias = (this._exportTemplates.find((t) => t.isDefault) ?? this._exportTemplates[0]).alias;
    }
  }

  private async _handleBatchPrintSelected(): Promise<void> {
    const invoiceIds = Array.from(this._selectedOrders);
    if (invoiceIds.length === 0 || this._isPrintingBatch) return;
    this._isPrintingBatch = true;
    const { data, error } = await MerchelloApi.batchPrintOrders({
      invoiceIds,
      templateAlias: this._selectedPrintAlias,
      hidePrices: this._selectedPrintAlias === "packing-slip-pdf",
    });
    this._isPrintingBatch = false;
    if (error || !data) {
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(this, "merchelloOrders_printFailed", "Print failed"),
          message:
            error?.message ??
            localizeTerm(this, "merchelloOrders_unableToGeneratePrint", "Unable to generate print document."),
        },
      });
      return;
    }
    triggerBlobDownload(data.blob, data.filename);
  }

  private async _handleBatchExportSelected(): Promise<void> {
    const invoiceIds = Array.from(this._selectedOrders);
    if (invoiceIds.length === 0 || this._isExportingBatch) return;
    this._isExportingBatch = true;
    const { data, error } = await MerchelloApi.batchExportOrders({
      invoiceIds,
      templateAlias: this._selectedExportAlias,
    });
    this._isExportingBatch = false;
    if (error || !data) {
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(this, "merchelloOrders_exportFailed", "Export failed"),
          message:
            error?.message ??
            localizeTerm(this, "merchelloOrders_unableToExportSelected", "Unable to export selected orders."),
        },
      });
      return;
    }
    triggerBlobDownload(data.blob, data.filename);
  }

  private _readStateFromUrl(): void {
    const params = new URLSearchParams(window.location.search);

    const tab = params.get("tab") as OrderListTab | null;
    if (tab && VALID_TABS.has(tab)) {
      this._activeTab = tab;
    }

    const search = params.get("search");
    if (search) {
      this._searchTerm = search;
      this._pendingSearchTerm = search;
    }

    const sortBy = params.get("sortBy") as OrderSortBy | null;
    if (sortBy && VALID_SORT_BY.has(sortBy)) {
      this._sortBy = sortBy;
    }

    const sortDir = params.get("sortDir");
    if (sortDir === "asc" || sortDir === "desc") {
      this._sortDir = sortDir;
    }

    const pageParam = Number.parseInt(params.get("page") ?? "", 10);
    if (Number.isFinite(pageParam) && pageParam >= 1) {
      this._page = pageParam;
    }
  }

  private _syncStateToUrl(): void {
    const params = new URLSearchParams();

    if (this._activeTab !== "all") {
      params.set("tab", this._activeTab);
    }
    if (this._searchTerm.trim()) {
      params.set("search", this._searchTerm.trim());
    }
    if (this._sortBy !== "date") {
      params.set("sortBy", this._sortBy);
    }
    if (this._sortDir !== "desc") {
      params.set("sortDir", this._sortDir);
    }
    if (this._page > 1) {
      params.set("page", String(this._page));
    }

    const queryString = params.toString();
    const nextUrl = `${window.location.pathname}${queryString ? `?${queryString}` : ""}`;
    if (nextUrl !== `${window.location.pathname}${window.location.search}`) {
      history.replaceState(history.state, "", nextUrl);
    }
  }

  private async _initializeAndLoad(): Promise<void> {
    const settings = await getStoreSettings();
    if (!this.#isConnected) return;
    this._pageSize = settings.defaultPaginationPageSize;
    this._loadOrders();
    this._loadStats();
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    this.#isConnected = false;
    window.removeEventListener(MERCHELLO_STORE_CHANGED_EVENT, this.#handleStoreChanged);
    if (this._searchDebounceTimer) {
      clearTimeout(this._searchDebounceTimer);
      this._searchDebounceTimer = null;
    }
  }

  private async _loadOrders(): Promise<void> {
    const requestId = ++this.#loadRequestId;
    this._isLoading = true;
    this._errorMessage = null;
    this._syncStateToUrl();

    const params: OrderListParams = {
      page: this._page,
      pageSize: this._pageSize,
      sortBy: this._sortBy,
      sortDir: this._sortDir,
    };

    // Apply search filter
    if (this._searchTerm.trim()) {
      params.search = this._searchTerm.trim();
    }

    // Apply tab filters (active-only on operational fulfillment/payment queues so cancelled orders don't pollute them)
    if (this._activeTab === "readyToShip") {
      params.paymentStatus = "paid";
      params.fulfillmentStatus = "unfulfilled";
      params.cancellationStatus = "active";
    } else if (this._activeTab === "unfulfilled") {
      params.fulfillmentStatus = "unfulfilled";
      params.cancellationStatus = "active";
    } else if (this._activeTab === "unpaid") {
      params.paymentStatus = "unpaid";
      params.cancellationStatus = "active";
    } else if (this._activeTab === "cancelled") {
      params.cancellationStatus = "cancelled";
    }

    const { data, error } = await MerchelloApi.getOrders(params);

    if (!this.#isConnected || requestId !== this.#loadRequestId) return;

    if (error) {
      this._errorMessage = error.message;
      this._isLoading = false;
      return;
    }

    if (data) {
      this._orders = data.items;
      this._totalItems = data.totalItems;
      this._totalPages = data.totalPages;
      const visibleIds = new Set(data.items.map((order) => order.id));
      this._selectedOrders = new Set(
        Array.from(this._selectedOrders).filter((id) => visibleIds.has(id)),
      );
    }

    this._isLoading = false;
  }

  private async _loadStats(): Promise<void> {
    this._isLoadingStats = true;
    const { data } = await MerchelloApi.getOrderStats();
    if (!this.#isConnected) return;
    if (data) {
      this._stats = data;
    }
    this._isLoadingStats = false;
  }

  private _clearPendingSearchTimer(): void {
    if (this._searchDebounceTimer) {
      clearTimeout(this._searchDebounceTimer);
      this._searchDebounceTimer = null;
    }
  }

  private _handleTabClick(tab: OrderListTab): void {
    if (this._activeTab === tab) return;
    this._clearPendingSearchTimer();
    this._searchTerm = this._pendingSearchTerm;
    this._activeTab = tab;
    this._page = 1;
    this._selectedOrders = new Set();
    this._loadOrders();
  }

  private _handleSortChange(e: CustomEvent<OrderSortChangeEventDetail>): void {
    this._sortBy = e.detail.sortBy;
    this._sortDir = e.detail.sortDir;
    this._page = 1;
    this._selectedOrders = new Set();
    this._loadOrders();
  }

  private _handleSearchInput(e: Event): void {
    const input = e.target as HTMLInputElement;
    this._pendingSearchTerm = input.value;

    // Debounce search to avoid excessive API calls
    this._clearPendingSearchTimer();

    this._searchDebounceTimer = setTimeout(() => {
      this._searchTerm = this._pendingSearchTerm;
      this._page = 1;
      this._selectedOrders = new Set();
      this._loadOrders();
    }, 300);
  }

  private _handleSearchClear(): void {
    this._clearPendingSearchTimer();
    this._pendingSearchTerm = "";
    this._searchTerm = "";
    this._page = 1;
    this._selectedOrders = new Set();
    this._loadOrders();
  }

  private _handleClearAllFilters(): void {
    this._clearPendingSearchTimer();
    this._activeTab = "all";
    this._pendingSearchTerm = "";
    this._searchTerm = "";
    this._page = 1;
    this._selectedOrders = new Set();
    this._loadOrders();
  }

  private _handlePageChange(e: CustomEvent<PageChangeEventDetail>): void {
    this._page = e.detail.page;
    this._selectedOrders = new Set();
    this._loadOrders();
  }

  private _getPaginationState(): PaginationState {
    return {
      page: this._page,
      pageSize: this._pageSize,
      totalItems: this._totalItems,
      totalPages: this._totalPages,
    };
  }

  private _handleSelectionChange(e: CustomEvent<OrderSelectionChangeEventDetail>): void {
    this._selectedOrders = new Set(e.detail.selectedIds);
    this.requestUpdate();
  }

  private _handleOrderClick(e: CustomEvent<OrderClickEventDetail>): void {
    navigateToOrderDetail(e.detail.orderId);
  }

  private _hasActiveFilters(): boolean {
    return this._activeTab !== "all" || this._searchTerm.trim().length > 0;
  }

  private async _handleDeleteSelected(): Promise<void> {
    const count = this._selectedOrders.size;
    if (count === 0) return;

    const modalContext = this.#modalManager?.open(this, UMB_CONFIRM_MODAL, {
      data: {
        headline:
          count === 1
            ? localizeTerm(this, "merchelloOrders_deleteOrdersHeadlineSingular", "Delete %0% order", count)
            : localizeTerm(this, "merchelloOrders_deleteOrdersHeadlinePlural", "Delete %0% orders", count),
        content:
          count === 1
            ? localizeTerm(
                this,
                "merchelloOrders_deleteOrdersConfirmSingular",
                "Delete %0% selected order? Reserved stock will be released and the order will be removed from active views. This action cannot be undone.",
                count,
              )
            : localizeTerm(
                this,
                "merchelloOrders_deleteOrdersConfirmPlural",
                "Delete %0% selected orders? Reserved stock will be released and the orders will be removed from active views. This action cannot be undone.",
                count,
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

    this._isDeleting = true;

    const ids = Array.from(this._selectedOrders);
    const { data, error } = await MerchelloApi.deleteOrders(ids);

    if (!this.#isConnected) return;

    this._isDeleting = false;

    if (error) {
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(this, "merchelloCommon_failedToDelete", "Failed to delete"),
          message:
            error.message || localizeTerm(this, "merchelloOrders_couldNotDeleteOrders", "Could not delete orders"),
        },
      });
      return;
    }

    const deletedCount = data?.deletedCount ?? count;
    if (deletedCount === 0) {
      this.#notificationContext?.peek("warning", {
        data: {
          headline: localizeTerm(this, "merchelloOrders_noOrdersDeleted", "No orders deleted"),
          message: localizeTerm(
            this,
            "merchelloOrders_noOrdersDeletedMessage",
            "Selected orders were already deleted or could not be removed.",
          ),
        },
      });
    } else if (deletedCount < count) {
      this.#notificationContext?.peek("warning", {
        data: {
          headline: localizeTerm(this, "merchelloOrders_partiallyDeleted", "Partially deleted"),
          message: localizeTerm(
            this,
            "merchelloOrders_partiallyDeletedMessage",
            "Deleted %0% of %1% selected orders.",
            deletedCount,
            count,
          ),
        },
      });
    } else {
      this.#notificationContext?.peek("positive", {
        data: {
          headline: localizeTerm(this, "merchelloOrders_ordersDeleted", "Orders deleted"),
          message:
            deletedCount === 1
              ? localizeTerm(
                  this,
                  "merchelloOrders_ordersDeletedSingular",
                  "%0% order deleted successfully.",
                  deletedCount,
                )
              : localizeTerm(
                  this,
                  "merchelloOrders_ordersDeletedPlural",
                  "%0% orders deleted successfully.",
                  deletedCount,
                ),
        },
      });
    }

    // Clear selection and reload
    this._selectedOrders = new Set();
    this._loadOrders();
    this._loadStats();
  }

  private async _handleExport(): Promise<void> {
    if (!this.#modalManager) return;

    const modal = this.#modalManager.open(this, MERCHELLO_EXPORT_MODAL, {
      data: {},
    });

    const result = await modal.onSubmit().catch(() => undefined);
    if (!this.#isConnected) return;

    if (result?.exported) {
      const message =
        typeof result.count === "number"
          ? result.count === 1
            ? localizeTerm(
                this,
                "merchelloOrders_ordersExportedSingular",
                "%0% order exported to CSV.",
                result.count,
              )
            : localizeTerm(
                this,
                "merchelloOrders_ordersExportedPlural",
                "%0% orders exported to CSV.",
                result.count,
              )
          : localizeTerm(this, "merchelloOrders_ordersExportedGeneric", "Orders exported to CSV.");
      this.#notificationContext?.peek("positive", {
        data: {
          headline: localizeTerm(this, "merchelloOrders_exportComplete", "Export complete"),
          message,
        },
      });
    }
  }

  private async _handleCreateOrder(): Promise<void> {
    if (!this.#modalManager) return;

    const modal = this.#modalManager.open(this, MERCHELLO_CREATE_ORDER_MODAL, {
      data: {},
    });

    const result = await modal.onSubmit().catch(() => undefined);
    if (!this.#isConnected) return;

    if (result?.isCreated && result.invoiceId) {
      if (result.shouldOpenEdit) {
        // Refresh list once so the newly created draft appears immediately behind the edit modal
        this._loadOrders();
        this._loadStats();

        // Open the edit modal to add products, discounts, etc.
        const editModal = this.#modalManager.open(this, MERCHELLO_EDIT_ORDER_MODAL, {
          data: { invoiceId: result.invoiceId },
        });

        const editResult = await editModal.onSubmit().catch(() => undefined);
        if (!this.#isConnected) return;

        // Only reload again if the edit modal saved changes
        if (editResult?.isSaved) {
          this._loadOrders();
          this._loadStats();
        }
      } else {
        // Navigate to the order detail
        navigateToOrderDetail(result.invoiceId);
      }
    }
  }

  /** Columns to show in the order table */
  private _getTableColumns(): OrderColumnKey[] {
    const isAllStores = (getActiveStoreId() ?? "").toLowerCase() === ALL_STORES_TOKEN;
    const cols: OrderColumnKey[] = ["select", "invoiceNumber"];
    if (isAllStores) {
      cols.push("store");
    }
    cols.push("date", "customer", "channel", "total", "paymentStatus", "fulfillmentStatus", "itemCount");
    return cols;
  }

  private _renderLoadingState(): unknown {
    return html`<div class="loading"><uui-loader></uui-loader></div>`;
  }

  private _renderErrorState(): unknown {
    return html`
      <div class="error" role="alert">
        <uui-icon name="icon-alert"></uui-icon>
        <span>${this._errorMessage}</span>
        <uui-button
          look="secondary"
          label=${localizeTerm(this, "merchelloOrders_retryLoadingOrders", "Retry loading orders")}
          @click=${() => this._loadOrders()}
        >
          ${localizeTerm(this, "merchelloCommon_retry", "Retry")}
        </uui-button>
      </div>
    `;
  }

  private _renderEmptyState(): unknown {
    if (this._hasActiveFilters()) {
      const clearFiltersLabel = localizeTerm(this, "merchelloCommon_clearFilters", "Clear filters");
      return html`
        <merchello-empty-state
          icon="icon-search"
          headline=${localizeTerm(this, "merchelloOrders_emptyFilteredHeadline", "No orders match your filters")}
          message=${localizeTerm(
            this,
            "merchelloOrders_emptyFilteredMessage",
            "Try a different search term or clear filters.",
          )}>
          <uui-button
            slot="actions"
            look="secondary"
            label=${clearFiltersLabel}
            @click=${this._handleClearAllFilters}
          >
            ${clearFiltersLabel}
          </uui-button>
        </merchello-empty-state>
      `;
    }

    return html`
      <merchello-empty-state
        icon="icon-receipt-dollar"
        headline=${localizeTerm(this, "merchelloOrders_emptyHeadline", "No orders found")}
        message=${localizeTerm(
          this,
          "merchelloOrders_emptyMessage",
          "Orders will appear here once customers place them.",
        )}>
      </merchello-empty-state>
    `;
  }

  private _renderOrdersTable(): unknown {
    const canDeleteOrders = this.#permissions.has(MERCHELLO_PERMISSIONS.ordersDelete);
    const canReadOrders = this.#permissions.has(MERCHELLO_PERMISSIONS.ordersRead);
    const canSelectRows = canDeleteOrders || canReadOrders;
    return html`
      <merchello-order-table
        .orders=${this._orders}
        .columns=${this._getTableColumns()}
        .selectable=${canSelectRows}
        .clickable=${true}
        .sortable=${true}
        .sortBy=${this._sortBy}
        .sortDir=${this._sortDir}
        .selectedIds=${canSelectRows ? Array.from(this._selectedOrders) : []}
        @order-click=${this._handleOrderClick}
        @selection-change=${this._handleSelectionChange}
        @sort-change=${this._handleSortChange}
      ></merchello-order-table>

      <!-- Pagination -->
      <merchello-pagination
        .state=${this._getPaginationState()}
        .disabled=${this._isLoading}
        @page-change=${this._handlePageChange}
      ></merchello-pagination>
    `;
  }

  private _renderOrdersContent(): unknown {
    if (this._isLoading) {
      return this._renderLoadingState();
    }
    if (this._errorMessage) {
      return this._renderErrorState();
    }
    if (this._orders.length === 0) {
      return this._renderEmptyState();
    }
    return this._renderOrdersTable();
  }

  override render() {
    const allLabel = localizeTerm(this, "merchelloCommon_all", "All");
    const readyToShipLabel = localizeTerm(this, "merchelloOrders_tabReadyToShip", "Ready to ship");
    const unfulfilledLabel = localizeTerm(this, "merchelloStatus_unfulfilled", "Unfulfilled");
    const unpaidLabel = localizeTerm(this, "merchelloStatus_unpaid", "Unpaid");
    const cancelledLabel = localizeTerm(this, "merchelloStatus_cancelled", "Cancelled");
    const exportLabel = localizeTerm(this, "merchelloCommon_export", "Export");
    const createOrderLabel = localizeTerm(this, "merchelloOrders_createOrder", "Create order");

    return html`
      <umb-body-layout header-fit-height main-no-padding>
      <div class="orders-container layout-container">
        <!-- Stats Grid -->
        <div class="stats-grid">
          <uui-box>
            <div class="stat-content">
              <div class="stat-icon stat-icon--orders">
                <uui-icon name="icon-receipt-dollar"></uui-icon>
              </div>
              <div class="stat-details">
                <div class="stat-number">${this._isLoadingStats && !this._stats ? "—" : formatNumber(this._stats?.ordersToday ?? 0)}</div>
                <div class="stat-label">${localizeTerm(this, "merchelloOrders_ordersToday", "Orders Today")}</div>
              </div>
            </div>
          </uui-box>
          <uui-box>
            <div class="stat-content">
              <div class="stat-icon stat-icon--items">
                <uui-icon name="icon-box"></uui-icon>
              </div>
              <div class="stat-details">
                <div class="stat-number">${this._isLoadingStats && !this._stats ? "—" : formatNumber(this._stats?.itemsOrderedToday ?? 0)}</div>
                <div class="stat-label">${localizeTerm(this, "merchelloOrders_itemsOrderedToday", "Items Ordered Today")}</div>
              </div>
            </div>
          </uui-box>
          <uui-box>
            <div class="stat-content">
              <div class="stat-icon stat-icon--fulfilled">
                <uui-icon name="icon-check"></uui-icon>
              </div>
              <div class="stat-details">
                <div class="stat-number">${this._isLoadingStats && !this._stats ? "—" : formatNumber(this._stats?.ordersFulfilledToday ?? 0)}</div>
                <div class="stat-label">${localizeTerm(this, "merchelloOrders_ordersFulfilledToday", "Orders Fulfilled Today")}</div>
              </div>
            </div>
          </uui-box>
          <uui-box class="stat-box--outstanding">
            <a
              class="stat-link"
              href=${getOutstandingListHref({ accountCustomersOnly: false })}
              aria-label=${localizeTerm(this, "merchelloOrders_viewOutstandingInvoicesLabel", "View outstanding invoices")}
            >
              <div class="stat-content stat-content--clickable">
                <div class="stat-icon stat-icon--outstanding">
                  <uui-icon name="icon-timer"></uui-icon>
                </div>
                <div class="stat-details">
                  <div class="stat-number">
                    ${this._isLoadingStats && !this._stats
                      ? "—"
                      : formatCurrency(this._stats?.totalOutstandingValue ?? 0, this._stats?.currencyCode || undefined)}
                  </div>
                  <div class="stat-label">
                    ${this._stats?.outstandingInvoiceCount
                      ? localizeTerm(
                          this,
                          "merchelloOrders_outstandingCount",
                          "Outstanding (%0%)",
                          formatNumber(this._stats.outstandingInvoiceCount),
                        )
                      : localizeTerm(this, "merchello_outstanding", "Outstanding")}
                  </div>
                  ${this._stats?.overdueInvoiceCount
                    ? html`<div class="stat-overdue">
                        ${localizeTerm(
                          this,
                          "merchelloOrders_overdueCount",
                          "%0% overdue",
                          formatNumber(this._stats.overdueInvoiceCount),
                        )}
                      </div>`
                    : nothing}
                </div>
              </div>
            </a>
          </uui-box>
        </div>

        <!-- Search and Tabs Row -->
        <div class="filters">
          <div class="filters-top">
            <div class="search-box">
              <uui-input
                type="search"
                placeholder=${localizeTerm(
                  this,
                  "merchelloOrders_searchPlaceholder",
                  "Search orders by invoice #, name, postcode, or email...",
                )}
                .value=${this._pendingSearchTerm}
                @input=${this._handleSearchInput}
                label=${localizeTerm(this, "merchelloOrders_searchLabel", "Search orders")}
              >
                <uui-icon name="icon-search" slot="prepend"></uui-icon>
                ${this._pendingSearchTerm
                  ? html`
                      <uui-button
                        slot="append"
                        compact
                        look="secondary"
                        label=${localizeTerm(this, "merchelloOrders_clearSearch", "Clear search")}
                        @click=${this._handleSearchClear}
                      >
                        <uui-icon name="icon-wrong"></uui-icon>
                      </uui-button>
                    `
                  : nothing}
              </uui-input>
            </div>
            <div class="header-actions">
              ${this._selectedOrders.size > 0 && this.#permissions.has(MERCHELLO_PERMISSIONS.ordersRead)
                ? html`
                    <div class="batch-doc-group">
                      <uui-select
                        label=${localizeTerm(this, "merchelloOrders_printTemplateLabel", "Print template")}
                        .options=${this._printTemplates.map((t) => ({
                          name: t.name,
                          value: t.alias,
                          selected: t.alias === this._selectedPrintAlias,
                        }))}
                        @change=${(e: Event) => (this._selectedPrintAlias = (e.target as HTMLSelectElement).value)}
                      ></uui-select>
                      <uui-button
                        look="secondary"
                        label=${localizeTerm(this, "merchelloOrders_printSelectedLabel", "Print selected")}
                        ?disabled=${this._isPrintingBatch}
                        @click=${this._handleBatchPrintSelected}
                      >
                        ${this._isPrintingBatch
                          ? localizeTerm(this, "merchelloOrders_printing", "Printing...")
                          : localizeTerm(this, "merchelloOrders_printCount", "Print (%0%)", this._selectedOrders.size)}
                      </uui-button>
                    </div>
                  `
                : nothing}
              ${this._selectedOrders.size > 0 &&
              this.#permissions.hasAll([MERCHELLO_PERMISSIONS.ordersRead, MERCHELLO_PERMISSIONS.customersExport])
                ? html`
                    <div class="batch-doc-group">
                      <uui-select
                        label=${localizeTerm(this, "merchelloOrders_exportTemplateLabel", "Export template")}
                        .options=${this._exportTemplates.map((t) => ({
                          name: t.name,
                          value: t.alias,
                          selected: t.alias === this._selectedExportAlias,
                        }))}
                        @change=${(e: Event) => (this._selectedExportAlias = (e.target as HTMLSelectElement).value)}
                      ></uui-select>
                      <uui-button
                        look="secondary"
                        label=${localizeTerm(this, "merchelloOrders_exportSelectedLabel", "Export selected")}
                        ?disabled=${this._isExportingBatch}
                        @click=${this._handleBatchExportSelected}
                      >
                        ${this._isExportingBatch
                          ? localizeTerm(this, "merchelloOrders_exporting", "Exporting...")
                          : localizeTerm(this, "merchelloOrders_exportCount", "Export (%0%)", this._selectedOrders.size)}
                      </uui-button>
                    </div>
                  `
                : nothing}
              <merchello-bulk-actions-slot
                target="orders"
                .selectedIds=${Array.from(this._selectedOrders)}
                .storeId=${getActiveStoreId() ?? null}
                @merchello-bulk-action=${() => {
                  this._selectedOrders = new Set();
                  void this._loadOrders();
                }}
              ></merchello-bulk-actions-slot>
              ${this._selectedOrders.size > 0 && this.#permissions.has(MERCHELLO_PERMISSIONS.ordersDelete)
                ? html`
                    <uui-button
                      look="primary"
                      color="danger"
                      label=${localizeTerm(this, "merchelloCommon_delete", "Delete")}
                      ?disabled=${this._isDeleting}
                      @click=${this._handleDeleteSelected}
                    >
                      ${this._isDeleting
                        ? localizeTerm(this, "merchelloCommon_deleting", "Deleting...")
                        : localizeTerm(this, "merchelloOrders_deleteCount", "Delete (%0%)", this._selectedOrders.size)}
                    </uui-button>
                  `
                : nothing}
              ${this.#permissions.hasAll([MERCHELLO_PERMISSIONS.ordersRead, MERCHELLO_PERMISSIONS.customersExport])
                ? html`<uui-button look="secondary" label=${exportLabel} @click=${this._handleExport}>${exportLabel}</uui-button>`
                : nothing}
              ${this.#permissions.has(MERCHELLO_PERMISSIONS.ordersWrite)
                ? html`<uui-button look="primary" color="positive" label=${createOrderLabel} @click=${this._handleCreateOrder}>${createOrderLabel}</uui-button>`
                : nothing}
            </div>
          </div>

          <uui-tab-group class="tabs">
            <uui-tab
              label=${allLabel}
              ?active=${this._activeTab === "all"}
              @click=${() => this._handleTabClick("all")}
            >
              ${allLabel}
            </uui-tab>
            <uui-tab
              label=${readyToShipLabel}
              ?active=${this._activeTab === "readyToShip"}
              @click=${() => this._handleTabClick("readyToShip")}
            >
              ${readyToShipLabel}
            </uui-tab>
            <uui-tab
              label=${unfulfilledLabel}
              ?active=${this._activeTab === "unfulfilled"}
              @click=${() => this._handleTabClick("unfulfilled")}
            >
              ${unfulfilledLabel}
            </uui-tab>
            <uui-tab
              label=${unpaidLabel}
              ?active=${this._activeTab === "unpaid"}
              @click=${() => this._handleTabClick("unpaid")}
            >
              ${unpaidLabel}
            </uui-tab>
            <uui-tab
              label=${cancelledLabel}
              ?active=${this._activeTab === "cancelled"}
              @click=${() => this._handleTabClick("cancelled")}
            >
              ${cancelledLabel}
            </uui-tab>
          </uui-tab-group>
        </div>

        <!-- Orders Table -->
        ${this._renderOrdersContent()}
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

    .stats-grid {
      display: grid;
      grid-template-columns: repeat(2, 1fr);
      gap: var(--uui-size-space-5);
      margin: 0;
    }

    @media (min-width: 1100px) {
      .stats-grid {
        grid-template-columns: repeat(4, 1fr);
      }
    }

    .stats-grid uui-box {
      --uui-box-default-padding: var(--uui-size-space-4);
    }

    .stat-content {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-4);
    }

    .stat-icon {
      display: flex;
      align-items: center;
      justify-content: center;
      width: 48px;
      height: 48px;
      border-radius: 12px;
      flex-shrink: 0;
    }

    .stat-icon uui-icon {
      font-size: 24px;
    }

    .stat-icon--orders {
      background: var(--uui-color-interactive);
      color: var(--uui-color-selected-contrast, #fff);
    }

    .stat-icon--items {
      background: var(--uui-color-default-standalone);
      color: var(--uui-color-default-contrast);
    }

    .stat-icon--fulfilled {
      background: var(--uui-color-positive-standalone);
      color: var(--uui-color-positive-contrast);
    }

    .stat-icon--outstanding {
      background: var(--merchello-color-warning-status-background, #8a6500);
      color: #fff;
    }

    .stat-box--outstanding {
      --uui-box-default-padding: 0;
    }

    .stat-link {
      display: block;
      width: 100%;
      box-sizing: border-box;
      padding: var(--uui-size-space-4);
      border-radius: inherit;
      text-align: start;
      text-decoration: none;
      cursor: pointer;
      transition: transform 0.15s ease, box-shadow 0.15s ease;
      color: inherit;
    }

    .stat-link:hover {
      transform: translateY(-2px);
      box-shadow: 0 4px 8px rgba(0, 0, 0, 0.08);
    }

    .stat-link:focus-visible {
      outline: 2px solid var(--uui-color-interactive);
      outline-offset: -2px;
      box-shadow: 0 4px 8px rgba(0, 0, 0, 0.08);
    }

    .stat-content--clickable {
      position: relative;
    }

    .stat-overdue {
      font-size: 0.75rem;
      color: var(--uui-color-danger);
      font-weight: 600;
    }

    .stat-details {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-1);
      min-width: 0;
      overflow: hidden;
    }

    .stat-number {
      font-size: 2rem;
      font-weight: 700;
      color: var(--uui-color-text);
      line-height: 1;
      overflow: hidden;
      text-overflow: ellipsis;
      white-space: nowrap;
    }

    .stat-label {
      font-size: var(--uui-type-small-size);
      color: var(--uui-color-text-alt);
    }

    .search-box uui-icon[slot="prepend"] {
      margin-inline-start: 2px;
      color: var(--uui-color-text-alt);
    }

    .loading {
      display: flex;
      justify-content: center;
      padding: var(--uui-size-space-6);
    }

    .error {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
      padding: var(--uui-size-space-4);
      background: var(--uui-color-danger-standalone);
      color: var(--uui-color-danger-contrast);
      border-radius: var(--uui-border-radius);
    }

    .error span {
      flex: 1;
    }

    merchello-pagination {
      padding: var(--uui-size-space-3);
      border-top: 1px solid var(--uui-color-border);
    }

    .batch-doc-group {
      display: inline-flex;
      align-items: center;
      gap: var(--uui-size-space-2);
    }
  `,
  ];
}

export default MerchelloOrdersListElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-orders-list": MerchelloOrdersListElement;
  }
}
