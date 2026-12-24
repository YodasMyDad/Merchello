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
  type OrderFilterOptionsDto,
  type BulkOrderActionResultDto,
} from "@orders/types/order.types.js";
import { triggerBlobDownload } from "@shared/utils/file-download.js";
import { MerchelloApi } from "@api/merchello-api.js";
import { getStoreSettings } from "@api/store-settings.js";
import type { PaginationState, PageChangeEventDetail } from "@shared/types/pagination.types.js";
import "@shared/components/pagination.element.js";
import "@shared/components/merchello-empty-state.element.js";
import "@shared/components/tag-input.element.js";
import type { MerchelloTagInputElement } from "@shared/components/tag-input.element.js";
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
import { describeRefusals } from "@orders/utils/delete-refusals.utils.js";

type OrderListTab = "all" | "readyToShip" | "unfulfilled" | "unpaid" | "cancelled";
type ArchiveViewFilter = "active" | "archived" | "all";
type BulkActionPanel = "none" | "tags" | "customStatus" | "cancel";

const VALID_TABS = new Set<OrderListTab>(["all", "readyToShip", "unfulfilled", "unpaid", "cancelled"]);
const VALID_ARCHIVE_FILTERS = new Set<ArchiveViewFilter>(["active", "archived", "all"]);
const VALID_SORT_BY = new Set<OrderSortBy>(["date", "total", "customer", "invoiceNumber"]);
const CLEAR_CUSTOM_STATUS_VALUE = "__clear__";

interface BulkFailureSummary {
  actionLabel: string;
  items: Array<{ invoiceId: string; invoiceNumber: string; message: string }>;
}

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

  // Order Ops Cockpit filters
  @state() private _archivedFilter: ArchiveViewFilter = "active";
  @state() private _showFilters = false;
  @state() private _filterOptions: OrderFilterOptionsDto | null = null;
  @state() private _dateFrom = "";
  @state() private _dateTo = "";
  @state() private _customOrderStatusId = "";
  @state() private _channelFilter = "";
  @state() private _sourceTypeFilter = "";
  @state() private _warehouseIdFilter = "";
  @state() private _paymentProviderFilter = "";
  @state() private _currencyFilter = "";
  @state() private _tagFilter = "";

  // Order Ops bulk actions state
  @state() private _isRunningBulkAction = false;
  @state() private _activeBulkPanel: BulkActionPanel = "none";
  @state() private _bulkAddTags: string[] = [];
  @state() private _bulkRemoveTags: string[] = [];
  @state() private _bulkCustomStatusId = "";
  @state() private _bulkCancelReason = "";
  @state() private _bulkFailures: BulkFailureSummary | null = null;

  private _searchDebounceTimer: ReturnType<typeof setTimeout> | null = null;
  #modalManager?: UmbModalManagerContext;
  #notificationContext?: UmbNotificationContext;
  #permissions = new MerchelloPermissionsController(this);
  #isConnected = false;
  #loadRequestId = 0;
  #statsRequestId = 0;
  #filterOptionsRequestId = 0;
  #documentTemplatesRequestId = 0;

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
    this._clearPendingSearchTimer();
    this._selectedOrders = new Set();
    this._activeBulkPanel = "none";
    this._bulkAddTags = [];
    this._bulkRemoveTags = [];
    this._bulkCustomStatusId = "";
    this._bulkCancelReason = "";
    this._bulkFailures = null;
    this._stats = null;
    this._filterOptions = null;
    this._orders = [];
    this._totalItems = 0;
    this._totalPages = 0;
    this._errorMessage = null;
    this._activeTab = "all";
    this._archivedFilter = "active";
    this._pendingSearchTerm = "";
    this._searchTerm = "";
    this._dateFrom = "";
    this._dateTo = "";
    this._customOrderStatusId = "";
    this._channelFilter = "";
    this._sourceTypeFilter = "";
    this._warehouseIdFilter = "";
    this._paymentProviderFilter = "";
    this._currencyFilter = "";
    this._tagFilter = "";
    this._page = 1;
    void this._initializeAndLoad();
    void this._loadDocumentTemplates();
    void this._loadFilterOptions();
  };

  override connectedCallback(): void {
    super.connectedCallback();
    this.#isConnected = true;
    window.addEventListener(MERCHELLO_STORE_CHANGED_EVENT, this.#handleStoreChanged);
    this._readStateFromUrl();
    this._initializeAndLoad();
    void this._loadDocumentTemplates();
    void this._loadFilterOptions();
  }

  private async _loadFilterOptions(): Promise<void> {
    const reqId = ++this.#filterOptionsRequestId;
    const { data } = await MerchelloApi.getOrderFilterOptions();
    if (!this.#isConnected || reqId !== this.#filterOptionsRequestId || !data) return;
    this._filterOptions = data;
  }

  private async _loadDocumentTemplates(): Promise<void> {
    const reqId = ++this.#documentTemplatesRequestId;
    const { data } = await MerchelloApi.getDocumentTemplates();
    if (!this.#isConnected || reqId !== this.#documentTemplatesRequestId || !data) return;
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

    const archived = params.get("archived") as ArchiveViewFilter | null;
    if (archived && VALID_ARCHIVE_FILTERS.has(archived)) {
      this._archivedFilter = archived;
    }

    this._dateFrom = params.get("dateFrom") ?? "";
    this._dateTo = params.get("dateTo") ?? "";
    this._customOrderStatusId = params.get("customOrderStatusId") ?? "";
    this._channelFilter = params.get("channel") ?? "";
    this._sourceTypeFilter = params.get("sourceType") ?? "";
    this._warehouseIdFilter = params.get("warehouseId") ?? "";
    this._paymentProviderFilter = params.get("paymentProvider") ?? "";
    this._currencyFilter = params.get("currency") ?? "";
    this._tagFilter = params.get("tag") ?? "";

    if (this._getActiveFacetFilterCount() > 0) {
      this._showFilters = true;
    }
  }

  private _syncStateToUrl(): void {
    const params = new URLSearchParams();

    if (this._activeTab !== "all") {
      params.set("tab", this._activeTab);
    }
    if (this._archivedFilter !== "active") {
      params.set("archived", this._archivedFilter);
    }
    if (this._searchTerm.trim()) {
      params.set("search", this._searchTerm.trim());
    }
    if (this._dateFrom) {
      params.set("dateFrom", this._dateFrom);
    }
    if (this._dateTo) {
      params.set("dateTo", this._dateTo);
    }
    if (this._customOrderStatusId) {
      params.set("customOrderStatusId", this._customOrderStatusId);
    }
    if (this._channelFilter) {
      params.set("channel", this._channelFilter);
    }
    if (this._sourceTypeFilter) {
      params.set("sourceType", this._sourceTypeFilter);
    }
    if (this._warehouseIdFilter) {
      params.set("warehouseId", this._warehouseIdFilter);
    }
    if (this._paymentProviderFilter) {
      params.set("paymentProvider", this._paymentProviderFilter);
    }
    if (this._currencyFilter) {
      params.set("currency", this._currencyFilter);
    }
    if (this._tagFilter) {
      params.set("tag", this._tagFilter);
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
      archivedStatus: this._archivedFilter,
    };

    // Apply search filter
    if (this._searchTerm.trim()) {
      params.search = this._searchTerm.trim();
    }

    // Apply cockpit facet filters
    if (this._dateFrom) params.dateFrom = this._dateFrom;
    if (this._dateTo) params.dateTo = this._dateTo;
    if (this._customOrderStatusId) params.customOrderStatusId = this._customOrderStatusId;
    if (this._channelFilter) params.channel = this._channelFilter;
    if (this._sourceTypeFilter) params.sourceType = this._sourceTypeFilter;
    if (this._warehouseIdFilter) params.warehouseId = this._warehouseIdFilter;
    if (this._paymentProviderFilter) params.paymentProvider = this._paymentProviderFilter;
    if (this._currencyFilter) params.currency = this._currencyFilter;
    if (this._tagFilter) params.tag = this._tagFilter;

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
      if (data.items.length === 0 && data.totalItems > 0 && this._page > 1) {
        this._page = Math.max(1, data.totalPages || this._page - 1);
        void this._loadOrders();
        return;
      }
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
    const reqId = ++this.#statsRequestId;
    this._isLoadingStats = true;
    const { data } = await MerchelloApi.getOrderStats();
    if (!this.#isConnected || reqId !== this.#statsRequestId) return;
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
    this._archivedFilter = "active";
    this._pendingSearchTerm = "";
    this._searchTerm = "";
    this._dateFrom = "";
    this._dateTo = "";
    this._customOrderStatusId = "";
    this._channelFilter = "";
    this._sourceTypeFilter = "";
    this._warehouseIdFilter = "";
    this._paymentProviderFilter = "";
    this._currencyFilter = "";
    this._tagFilter = "";
    this._page = 1;
    this._selectedOrders = new Set();
    this._loadOrders();
  }

  private _applyFilterChange(updater: () => void): void {
    updater();
    this._page = 1;
    this._selectedOrders = new Set();
    this._loadOrders();
  }

  private _handleTagClick(e: CustomEvent<{ tag: string }>): void {
    const tag = e.detail?.tag?.trim();
    if (!tag) return;
    this._showFilters = true;
    this._applyFilterChange(() => {
      this._tagFilter = tag;
    });
  }

  private _getActiveFacetFilterCount(): number {
    let count = 0;
    if (this._dateFrom) count++;
    if (this._dateTo) count++;
    if (this._customOrderStatusId) count++;
    if (this._channelFilter) count++;
    if (this._sourceTypeFilter) count++;
    if (this._warehouseIdFilter) count++;
    if (this._paymentProviderFilter) count++;
    if (this._currencyFilter) count++;
    if (this._tagFilter) count++;
    return count;
  }

  private _handlePageChange(e: CustomEvent<PageChangeEventDetail>): void {
    this._page = e.detail.page;
    this._selectedOrders = new Set();
    this._activeBulkPanel = "none";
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
    if (this._selectedOrders.size === 0) {
      this._activeBulkPanel = "none";
    }
    this.requestUpdate();
  }

  private _handleOrderClick(e: CustomEvent<OrderClickEventDetail>): void {
    navigateToOrderDetail(e.detail.orderId);
  }

  private _hasActiveFilters(): boolean {
    return (
      this._activeTab !== "all" ||
      this._archivedFilter !== "active" ||
      this._searchTerm.trim().length > 0 ||
      this._getActiveFacetFilterCount() > 0
    );
  }

  private _notifyBulkActionResult(actionLabel: string, result: BulkOrderActionResultDto): void {
    const parts: string[] = [];
    if (result.succeededCount > 0) {
      parts.push(
        localizeTerm(this, "merchelloOrders_bulkResultSucceeded", "%0% succeeded", result.succeededCount),
      );
    }
    if (result.stayedOnHoldCount) {
      parts.push(
        localizeTerm(
          this,
          "merchelloOrders_bulkResultStayedOnHold",
          "%0% on hold (only the custom status changed)",
          result.stayedOnHoldCount,
        ),
      );
    }
    if (result.skippedCount > 0) {
      parts.push(
        localizeTerm(this, "merchelloOrders_bulkResultSkipped", "%0% skipped", result.skippedCount),
      );
    }
    if (result.failedCount > 0) {
      parts.push(
        localizeTerm(this, "merchelloOrders_bulkResultFailed", "%0% failed", result.failedCount),
      );
    }

    const firstFailure = result.items.find((i) => !i.succeeded && !i.skipped && i.message)?.message;
    const summary =
      parts.length > 0
        ? parts.join(", ") + (firstFailure ? ` (${firstFailure})` : "")
        : localizeTerm(this, "merchelloOrders_bulkResultNoChanges", "No orders were updated.");

    const color =
      result.failedCount > 0
        ? result.succeededCount > 0
          ? "warning"
          : "danger"
        : result.succeededCount > 0 && !result.stayedOnHoldCount
          ? "positive"
          : "warning";

    this.#notificationContext?.peek(color, {
      data: {
        headline: actionLabel,
        message: summary,
      },
    });
  }

  private async _runBulkOperation(
    actionLabel: string,
    operation: (invoiceIds: string[]) => Promise<{ data?: BulkOrderActionResultDto; error?: { message: string } }>,
    options?: { refreshFilterOptions?: boolean },
  ): Promise<void> {
    const invoiceIds = Array.from(this._selectedOrders);
    if (invoiceIds.length === 0 || this._isRunningBulkAction) return;

    this._isRunningBulkAction = true;
    const { data, error } = await operation(invoiceIds);
    if (!this.#isConnected) return;
    this._isRunningBulkAction = false;

    if (error || !data) {
      this.#notificationContext?.peek("danger", {
        data: {
          headline: actionLabel,
          message: error?.message ?? localizeTerm(this, "merchelloCommon_errorOccurred", "An error occurred."),
        },
      });
      return;
    }

    this._notifyBulkActionResult(actionLabel, data);
    this._activeBulkPanel = "none";
    this._bulkAddTags = [];
    this._bulkRemoveTags = [];
    this._bulkCustomStatusId = "";
    this._bulkCancelReason = "";

    const failedItems = data.items.filter((i) => !i.succeeded && !i.skipped);
    if (failedItems.length > 0) {
      const orderMap = new Map(this._orders.map((o) => [o.id, o.invoiceNumber || o.id.substring(0, 8)]));
      this._bulkFailures = {
        actionLabel,
        items: failedItems.map((i) => ({
          invoiceId: i.invoiceId,
          invoiceNumber: i.invoiceNumber || orderMap.get(i.invoiceId) || i.invoiceId.substring(0, 8),
          message: i.message || localizeTerm(this, "merchelloCommon_errorOccurred", "An error occurred."),
        })),
      };
      this._selectedOrders = new Set(failedItems.map((i) => i.invoiceId));
    } else {
      this._bulkFailures = null;
      this._selectedOrders = new Set();
    }

    void this._loadOrders();
    void this._loadStats();
    if (options?.refreshFilterOptions) {
      void this._loadFilterOptions();
    }
  }

  private _closeBulkMorePopover(): void {
    const popover = this.shadowRoot?.querySelector<HTMLElement & { hidePopover?: () => void }>(
      "#orders-bulk-more-actions",
    );
    popover?.hidePopover?.();
  }

  private async _handleBulkApplyTags(): Promise<void> {
    const addInput = this.shadowRoot?.querySelector<MerchelloTagInputElement>("#bulk-add-tags-input");
    const removeInput = this.shadowRoot?.querySelector<MerchelloTagInputElement>("#bulk-remove-tags-input");
    const addTags = addInput ? addInput.commitPendingInput() : this._bulkAddTags;
    const removeTags = removeInput ? removeInput.commitPendingInput() : this._bulkRemoveTags;
    if (addTags.length === 0 && removeTags.length === 0) return;

    await this._runBulkOperation(
      localizeTerm(this, "merchelloOrders_bulkUpdateTags", "Update tags"),
      (invoiceIds) => MerchelloApi.bulkUpdateOrderTags({ invoiceIds, addTags, removeTags }),
      { refreshFilterOptions: true },
    );
  }

  private async _handleBulkArchive(isArchived: boolean): Promise<void> {
    const actionLabel = isArchived
      ? localizeTerm(this, "merchelloOrders_archiveOrders", "Archive orders")
      : localizeTerm(this, "merchelloOrders_unarchiveOrders", "Unarchive orders");
    await this._runBulkOperation(actionLabel, (invoiceIds) =>
      MerchelloApi.bulkArchiveOrders({ invoiceIds, isArchived }),
    );
  }

  private async _handleBulkFulfill(): Promise<void> {
    const count = this._selectedOrders.size;
    if (count === 0) return;

    const modalContext = this.#modalManager?.open(this, UMB_CONFIRM_MODAL, {
      data: {
        headline: localizeTerm(this, "merchelloOrders_bulkFulfillHeadline", "Fulfill %0% selected orders", count),
        content: localizeTerm(
          this,
          "merchelloOrders_bulkFulfillConfirm",
          "Create and mark shipments as shipped for all remaining unfulfilled items on the %0% selected orders? Cancelled, already fulfilled, or non-processing orders will be skipped.",
          count,
        ),
        confirmLabel: localizeTerm(this, "merchelloOrders_bulkFulfill", "Fulfill"),
        color: "positive",
      },
    });
    try {
      await modalContext?.onSubmit();
    } catch {
      return;
    }
    if (!this.#isConnected) return;

    await this._runBulkOperation(
      localizeTerm(this, "merchelloOrders_bulkFulfill", "Fulfill orders"),
      (invoiceIds) => MerchelloApi.bulkFulfillOrders({ invoiceIds, markAsShipped: true }),
    );
  }

  private async _handleBulkCapture(): Promise<void> {
    const count = this._selectedOrders.size;
    if (count === 0) return;

    const modalContext = this.#modalManager?.open(this, UMB_CONFIRM_MODAL, {
      data: {
        headline: localizeTerm(this, "merchelloOrders_bulkCaptureHeadline", "Capture payments for %0% orders", count),
        content: localizeTerm(
          this,
          "merchelloOrders_bulkCaptureConfirm",
          "Capture all authorized payments on the %0% selected orders? Orders without capturable authorized payments will be skipped.",
          count,
        ),
        confirmLabel: localizeTerm(this, "merchelloOrders_bulkCapture", "Capture"),
        color: "positive",
      },
    });
    try {
      await modalContext?.onSubmit();
    } catch {
      return;
    }
    if (!this.#isConnected) return;

    await this._runBulkOperation(
      localizeTerm(this, "merchelloOrders_bulkCapture", "Capture payments"),
      (invoiceIds) => MerchelloApi.bulkCaptureOrders({ invoiceIds }),
    );
  }

  private async _handleBulkAssignCustomStatus(): Promise<void> {
    if (!this._bulkCustomStatusId) return;
    const customOrderStatusId =
      this._bulkCustomStatusId === CLEAR_CUSTOM_STATUS_VALUE ? null : this._bulkCustomStatusId;
    await this._runBulkOperation(
      localizeTerm(this, "merchelloOrders_bulkCustomStatus", "Assign custom status"),
      (invoiceIds) =>
        MerchelloApi.bulkAssignOrderCustomStatus({
          invoiceIds,
          customOrderStatusId,
          syncMappedOrderStatus: true,
        }),
    );
  }

  private async _handleBulkCancel(): Promise<void> {
    const reason = this._bulkCancelReason.trim();
    const count = this._selectedOrders.size;
    if (!reason || count === 0) return;

    const modalContext = this.#modalManager?.open(this, UMB_CONFIRM_MODAL, {
      data: {
        headline: localizeTerm(this, "merchelloOrders_bulkCancelHeadline", "Cancel %0% selected orders", count),
        content: localizeTerm(
          this,
          "merchelloOrders_bulkCancelConfirm",
          "Cancel the %0% selected orders with reason \"%1%\"? Unfulfilled orders will be cancelled and reserved stock released. Already fulfilled or cancelled orders will be skipped.",
          count,
          reason,
        ),
        confirmLabel: localizeTerm(this, "merchelloOrders_cancelOrders", "Cancel orders"),
        color: "danger",
      },
    });
    try {
      await modalContext?.onSubmit();
    } catch {
      return;
    }
    if (!this.#isConnected) return;

    await this._runBulkOperation(
      localizeTerm(this, "merchelloOrders_cancelOrders", "Cancel orders"),
      (invoiceIds) => MerchelloApi.bulkCancelOrders({ invoiceIds, reason }),
    );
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
    if (data?.refused?.length) {
      this.#notificationContext?.stay("warning", {
        data: {
          headline: localizeTerm(
            this,
            "merchelloOrders_partiallyDeletedMessage",
            "Deleted %0% of %1% selected orders.",
            deletedCount,
            count,
          ),
          message: describeRefusals(data.refused),
        },
      });
    } else if (deletedCount === 0) {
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
        @tag-click=${this._handleTagClick}
      ></merchello-order-table>

      <!-- Pagination -->
      <merchello-pagination
        .state=${this._getPaginationState()}
        .disabled=${this._isLoading}
        @page-change=${this._handlePageChange}
      ></merchello-pagination>
    `;
  }

  private _renderActiveFilterChips(): unknown {
    const opts = this._filterOptions;
    const chips: Array<{ key: string; label: string; onClear: () => void }> = [];

    if (this._archivedFilter !== "active") {
      const archiveLabel =
        this._archivedFilter === "archived"
          ? localizeTerm(this, "merchelloOrders_archiveFilterArchived", "Archived")
          : localizeTerm(this, "merchelloOrders_archiveFilterAll", "All (incl. archived)");
      chips.push({
        key: "archived",
        label: `${localizeTerm(this, "merchelloOrders_archiveFilterLabel", "Archive view")}: ${archiveLabel}`,
        onClear: () => this._applyFilterChange(() => (this._archivedFilter = "active")),
      });
    }
    if (this._dateFrom) {
      chips.push({
        key: "dateFrom",
        label: `${localizeTerm(this, "merchelloOrders_filterDateFrom", "Date from")}: ${this._dateFrom}`,
        onClear: () => this._applyFilterChange(() => (this._dateFrom = "")),
      });
    }
    if (this._dateTo) {
      chips.push({
        key: "dateTo",
        label: `${localizeTerm(this, "merchelloOrders_filterDateTo", "Date to")}: ${this._dateTo}`,
        onClear: () => this._applyFilterChange(() => (this._dateTo = "")),
      });
    }
    if (this._customOrderStatusId) {
      const name =
        opts?.customOrderStatuses.find((s) => s.id === this._customOrderStatusId)?.name ??
        this._customOrderStatusId;
      chips.push({
        key: "customStatus",
        label: `${localizeTerm(this, "merchelloOrders_filterCustomStatus", "Custom status")}: ${name}`,
        onClear: () => this._applyFilterChange(() => (this._customOrderStatusId = "")),
      });
    }
    if (this._channelFilter) {
      chips.push({
        key: "channel",
        label: `${localizeTerm(this, "merchelloOrders_colChannel", "Channel")}: ${this._channelFilter}`,
        onClear: () => this._applyFilterChange(() => (this._channelFilter = "")),
      });
    }
    if (this._sourceTypeFilter) {
      chips.push({
        key: "source",
        label: `${localizeTerm(this, "merchelloOrders_filterSource", "Source")}: ${this._sourceTypeFilter}`,
        onClear: () => this._applyFilterChange(() => (this._sourceTypeFilter = "")),
      });
    }
    if (this._warehouseIdFilter) {
      const name =
        opts?.warehouses.find((w) => w.id === this._warehouseIdFilter)?.name ?? this._warehouseIdFilter;
      chips.push({
        key: "warehouse",
        label: `${localizeTerm(this, "merchelloOrders_filterWarehouse", "Warehouse")}: ${name}`,
        onClear: () => this._applyFilterChange(() => (this._warehouseIdFilter = "")),
      });
    }
    if (this._paymentProviderFilter) {
      const name =
        opts?.paymentProviders.find((p) => p.alias === this._paymentProviderFilter)?.displayName ??
        this._paymentProviderFilter;
      chips.push({
        key: "paymentProvider",
        label: `${localizeTerm(this, "merchelloOrders_filterPaymentProvider", "Payment provider")}: ${name}`,
        onClear: () => this._applyFilterChange(() => (this._paymentProviderFilter = "")),
      });
    }
    if (this._currencyFilter) {
      chips.push({
        key: "currency",
        label: `${localizeTerm(this, "merchelloCommon_currency", "Currency")}: ${this._currencyFilter}`,
        onClear: () => this._applyFilterChange(() => (this._currencyFilter = "")),
      });
    }
    if (this._tagFilter) {
      chips.push({
        key: "tag",
        label: `${localizeTerm(this, "merchelloOrders_filterTag", "Tag")}: ${this._tagFilter}`,
        onClear: () => this._applyFilterChange(() => (this._tagFilter = "")),
      });
    }

    if (chips.length === 0) return nothing;

    return html`
      <div class="active-filter-chips" role="region" aria-label=${localizeTerm(this, "merchelloOrders_activeFiltersRegion", "Active filters")}>
        ${chips.map(
          (chip) => html`
            <span class="active-filter-chip">
              <span>${chip.label}</span>
              <button
                type="button"
                class="active-filter-chip-remove"
                aria-label=${localizeTerm(this, "merchelloShared_removeNamedItem", "Remove %0%", chip.label)}
                @click=${chip.onClear}
              >
                <uui-icon name="icon-remove"></uui-icon>
              </button>
            </span>
          `,
        )}
        <uui-button
          compact
          look="secondary"
          label=${localizeTerm(this, "merchelloCommon_clearAll", "Clear all")}
          @click=${this._handleClearAllFilters}
        >
          ${localizeTerm(this, "merchelloCommon_clearAll", "Clear all")}
        </uui-button>
      </div>
    `;
  }

  private _renderBulkFailuresBanner(): unknown {
    if (!this._bulkFailures || this._bulkFailures.items.length === 0) return nothing;
    return html`
      <div class="bulk-failures-banner" role="alert">
        <div class="bulk-failures-header">
          <div class="bulk-failures-title">
            <uui-icon name="icon-alert"></uui-icon>
            <strong>
              ${localizeTerm(
                this,
                "merchelloOrders_bulkFailuresHeadline",
                "%0%: %1% order(s) could not be updated",
                this._bulkFailures.actionLabel,
                this._bulkFailures.items.length,
              )}
            </strong>
          </div>
          <uui-button
            compact
            look="secondary"
            label=${localizeTerm(this, "merchelloCommon_dismiss", "Dismiss")}
            @click=${() => (this._bulkFailures = null)}
          >
            ${localizeTerm(this, "merchelloCommon_dismiss", "Dismiss")}
          </uui-button>
        </div>
        <ul class="bulk-failures-list">
          ${this._bulkFailures.items.slice(0, 8).map(
            (item) => html`
              <li>
                <strong>${item.invoiceNumber}</strong>: ${item.message}
              </li>
            `,
          )}
          ${this._bulkFailures.items.length > 8
            ? html`
                <li class="muted">
                  ${localizeTerm(
                    this,
                    "merchelloOrders_bulkFailuresMore",
                    "+%0% more",
                    formatNumber(this._bulkFailures.items.length - 8),
                  )}
                </li>
              `
            : nothing}
        </ul>
      </div>
    `;
  }

  private _renderAdvancedFilters(): unknown {
    if (!this._showFilters) return nothing;
    const opts = this._filterOptions;
    const allOption = localizeTerm(this, "merchelloCommon_all", "All");

    return html`
      <div class="advanced-filters-panel">
        <div class="filter-field">
          <label for="orders-filter-date-from">${localizeTerm(this, "merchelloOrders_filterDateFrom", "Date from")}</label>
          <uui-input
            id="orders-filter-date-from"
            type="date"
            label=${localizeTerm(this, "merchelloOrders_filterDateFrom", "Date from")}
            .value=${this._dateFrom}
            .max=${this._dateTo || ""}
            @change=${(e: Event) =>
              this._applyFilterChange(() => (this._dateFrom = (e.target as HTMLInputElement).value))}
          ></uui-input>
        </div>
        <div class="filter-field">
          <label for="orders-filter-date-to">${localizeTerm(this, "merchelloOrders_filterDateTo", "Date to")}</label>
          <uui-input
            id="orders-filter-date-to"
            type="date"
            label=${localizeTerm(this, "merchelloOrders_filterDateTo", "Date to")}
            .value=${this._dateTo}
            .min=${this._dateFrom || ""}
            @change=${(e: Event) =>
              this._applyFilterChange(() => (this._dateTo = (e.target as HTMLInputElement).value))}
          ></uui-input>
        </div>
        ${(opts?.customOrderStatuses.length ?? 0) > 0
          ? html`
              <div class="filter-field">
                <label for="orders-filter-custom-status">${localizeTerm(this, "merchelloOrders_filterCustomStatus", "Custom status")}</label>
                <uui-select
                  id="orders-filter-custom-status"
                  label=${localizeTerm(this, "merchelloOrders_filterCustomStatus", "Custom status")}
                  .options=${[
                    { name: allOption, value: "", selected: !this._customOrderStatusId },
                    ...(opts?.customOrderStatuses ?? []).map((s) => ({
                      name: s.name,
                      value: s.id,
                      selected: this._customOrderStatusId === s.id,
                    })),
                  ]}
                  @change=${(e: Event) =>
                    this._applyFilterChange(() => (this._customOrderStatusId = (e.target as HTMLSelectElement).value))}
                ></uui-select>
              </div>
            `
          : nothing}
        ${(opts?.channels.length ?? 0) > 0
          ? html`
              <div class="filter-field">
                <label for="orders-filter-channel">${localizeTerm(this, "merchelloOrders_colChannel", "Channel")}</label>
                <uui-select
                  id="orders-filter-channel"
                  label=${localizeTerm(this, "merchelloOrders_colChannel", "Channel")}
                  .options=${[
                    { name: allOption, value: "", selected: !this._channelFilter },
                    ...(opts?.channels ?? []).map((c) => ({
                      name: c,
                      value: c,
                      selected: this._channelFilter === c,
                    })),
                  ]}
                  @change=${(e: Event) =>
                    this._applyFilterChange(() => (this._channelFilter = (e.target as HTMLSelectElement).value))}
                ></uui-select>
              </div>
            `
          : nothing}
        ${(opts?.sourceTypes.length ?? 0) > 0
          ? html`
              <div class="filter-field">
                <label for="orders-filter-source">${localizeTerm(this, "merchelloOrders_filterSource", "Source")}</label>
                <uui-select
                  id="orders-filter-source"
                  label=${localizeTerm(this, "merchelloOrders_filterSource", "Source")}
                  .options=${[
                    { name: allOption, value: "", selected: !this._sourceTypeFilter },
                    ...(opts?.sourceTypes ?? []).map((s) => ({
                      name: s,
                      value: s,
                      selected: this._sourceTypeFilter === s,
                    })),
                  ]}
                  @change=${(e: Event) =>
                    this._applyFilterChange(() => (this._sourceTypeFilter = (e.target as HTMLSelectElement).value))}
                ></uui-select>
              </div>
            `
          : nothing}
        ${(opts?.warehouses.length ?? 0) > 0
          ? html`
              <div class="filter-field">
                <label for="orders-filter-warehouse">${localizeTerm(this, "merchelloOrders_filterWarehouse", "Warehouse")}</label>
                <uui-select
                  id="orders-filter-warehouse"
                  label=${localizeTerm(this, "merchelloOrders_filterWarehouse", "Warehouse")}
                  .options=${[
                    { name: allOption, value: "", selected: !this._warehouseIdFilter },
                    ...(opts?.warehouses ?? []).map((w) => ({
                      name: w.name,
                      value: w.id,
                      selected: this._warehouseIdFilter === w.id,
                    })),
                  ]}
                  @change=${(e: Event) =>
                    this._applyFilterChange(() => (this._warehouseIdFilter = (e.target as HTMLSelectElement).value))}
                ></uui-select>
              </div>
            `
          : nothing}
        ${(opts?.paymentProviders.length ?? 0) > 0
          ? html`
              <div class="filter-field">
                <label for="orders-filter-payment-provider">${localizeTerm(this, "merchelloOrders_filterPaymentProvider", "Payment provider")}</label>
                <uui-select
                  id="orders-filter-payment-provider"
                  label=${localizeTerm(this, "merchelloOrders_filterPaymentProvider", "Payment provider")}
                  .options=${[
                    { name: allOption, value: "", selected: !this._paymentProviderFilter },
                    ...(opts?.paymentProviders ?? []).map((p) => ({
                      name: p.displayName,
                      value: p.alias,
                      selected: this._paymentProviderFilter === p.alias,
                    })),
                  ]}
                  @change=${(e: Event) =>
                    this._applyFilterChange(() => (this._paymentProviderFilter = (e.target as HTMLSelectElement).value))}
                ></uui-select>
              </div>
            `
          : nothing}
        ${(opts?.currencies.length ?? 0) > 0
          ? html`
              <div class="filter-field">
                <label for="orders-filter-currency">${localizeTerm(this, "merchelloCommon_currency", "Currency")}</label>
                <uui-select
                  id="orders-filter-currency"
                  label=${localizeTerm(this, "merchelloCommon_currency", "Currency")}
                  .options=${[
                    { name: allOption, value: "", selected: !this._currencyFilter },
                    ...(opts?.currencies ?? []).map((c) => ({
                      name: c,
                      value: c,
                      selected: this._currencyFilter === c,
                    })),
                  ]}
                  @change=${(e: Event) =>
                    this._applyFilterChange(() => (this._currencyFilter = (e.target as HTMLSelectElement).value))}
                ></uui-select>
              </div>
            `
          : nothing}
        ${(opts?.tags.length ?? 0) > 0 || Boolean(this._tagFilter)
          ? html`
              <div class="filter-field">
                <label for="orders-filter-tag">${localizeTerm(this, "merchelloOrders_filterTag", "Tag")}</label>
                <uui-select
                  id="orders-filter-tag"
                  label=${localizeTerm(this, "merchelloOrders_filterTag", "Tag")}
                  .options=${[
                    { name: allOption, value: "", selected: !this._tagFilter },
                    ...Array.from(
                      new Set([
                        ...(opts?.tags ?? []),
                        ...(this._tagFilter ? [this._tagFilter] : []),
                      ]),
                    ).map((t) => ({
                      name: t,
                      value: t,
                      selected: this._tagFilter === t,
                    })),
                  ]}
                  @change=${(e: Event) =>
                    this._applyFilterChange(() => (this._tagFilter = (e.target as HTMLSelectElement).value))}
                ></uui-select>
              </div>
            `
          : nothing}
        ${this._hasActiveFilters()
          ? html`
              <div class="filter-field filter-field--actions">
                <uui-button
                  look="secondary"
                  label=${localizeTerm(this, "merchelloCommon_clearFilters", "Clear filters")}
                  @click=${this._handleClearAllFilters}
                >
                  ${localizeTerm(this, "merchelloCommon_clearFilters", "Clear filters")}
                </uui-button>
              </div>
            `
          : nothing}
      </div>
    `;
  }

  private _renderBulkActionsBar(): unknown {
    if (this._selectedOrders.size === 0) return nothing;
    const count = this._selectedOrders.size;
    const canRead = this.#permissions.has(MERCHELLO_PERMISSIONS.ordersRead);
    const canWrite = this.#permissions.has(MERCHELLO_PERMISSIONS.ordersWrite);
    const canFulfil = this.#permissions.has(MERCHELLO_PERMISSIONS.ordersFulfil);
    const canDelete = this.#permissions.has(MERCHELLO_PERMISSIONS.ordersDelete);
    const canExport = this.#permissions.hasAll([MERCHELLO_PERMISSIONS.ordersRead, MERCHELLO_PERMISSIONS.customersExport]);

    const selectedItems = this._orders.filter((o) => this._selectedOrders.has(o.id));
    const hasUnarchivedSelected = selectedItems.some((o) => !o.isArchived);
    const hasArchivedSelected = selectedItems.some((o) => o.isArchived);
    const customStatuses = this._filterOptions?.customOrderStatuses ?? [];
    const availableTags = this._filterOptions?.tags ?? [];
    const hasMoreActions = canWrite || canDelete;

    return html`
      <div class="bulk-actions-bar" role="region" aria-label=${localizeTerm(this, "merchelloOrders_bulkActionsRegion", "Bulk order actions")}>
        <div class="bulk-actions-row">
          <div class="bulk-selection-summary">
            <strong>
              ${localizeTerm(this, "merchelloOrders_selectedCount", "%0% selected", count)}
            </strong>
            <uui-button
              compact
              look="secondary"
              label=${localizeTerm(this, "merchelloOrders_clearSelection", "Clear selection")}
              @click=${() => {
                this._selectedOrders = new Set();
                this._activeBulkPanel = "none";
              }}
            >
              ${localizeTerm(this, "merchelloCommon_clear", "Clear")}
            </uui-button>
          </div>

          <div class="bulk-action-buttons">
            ${canFulfil
              ? html`
                  <uui-button
                    compact
                    look="secondary"
                    label=${localizeTerm(this, "merchelloOrders_bulkFulfill", "Fulfill")}
                    ?disabled=${this._isRunningBulkAction}
                    @click=${() => void this._handleBulkFulfill()}
                  >
                    <uui-icon name="icon-truck"></uui-icon>
                    ${localizeTerm(this, "merchelloOrders_bulkFulfill", "Fulfill")}
                  </uui-button>
                `
              : nothing}
            ${canWrite
              ? html`
                  <uui-button
                    compact
                    look="secondary"
                    label=${localizeTerm(this, "merchelloOrders_bulkCapture", "Capture")}
                    ?disabled=${this._isRunningBulkAction}
                    @click=${() => void this._handleBulkCapture()}
                  >
                    <uui-icon name="icon-coins"></uui-icon>
                    ${localizeTerm(this, "merchelloOrders_bulkCapture", "Capture")}
                  </uui-button>
                  <uui-button
                    compact
                    look=${this._activeBulkPanel === "tags" ? "primary" : "secondary"}
                    label=${localizeTerm(this, "merchelloOrders_bulkTag", "Tag")}
                    ?disabled=${this._isRunningBulkAction}
                    @click=${() => {
                      this._closeBulkMorePopover();
                      this._activeBulkPanel = this._activeBulkPanel === "tags" ? "none" : "tags";
                    }}
                  >
                    <uui-icon name="icon-tags"></uui-icon>
                    ${localizeTerm(this, "merchelloOrders_bulkTag", "Tag")}
                  </uui-button>
                `
              : nothing}
            ${canRead && this._printTemplates.length > 0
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
                      compact
                      look="secondary"
                      label=${localizeTerm(this, "merchelloOrders_printSelectedLabel", "Print selected")}
                      ?disabled=${this._isPrintingBatch}
                      @click=${this._handleBatchPrintSelected}
                    >
                      ${this._isPrintingBatch
                        ? localizeTerm(this, "merchelloOrders_printing", "Printing...")
                        : localizeTerm(this, "merchelloOrders_printCount", "Print (%0%)", count)}
                    </uui-button>
                  </div>
                `
              : nothing}
            ${canExport && this._exportTemplates.length > 0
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
                      compact
                      look="secondary"
                      label=${localizeTerm(this, "merchelloOrders_exportSelectedLabel", "Export selected")}
                      ?disabled=${this._isExportingBatch}
                      @click=${this._handleBatchExportSelected}
                    >
                      ${this._isExportingBatch
                        ? localizeTerm(this, "merchelloOrders_exporting", "Exporting...")
                        : localizeTerm(this, "merchelloOrders_exportCount", "Export (%0%)", count)}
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
            ${hasMoreActions
              ? html`
                  <uui-button
                    compact
                    look="secondary"
                    popovertarget="orders-bulk-more-actions"
                    label=${localizeTerm(this, "merchelloCommon_moreActions", "More actions")}
                    ?disabled=${this._isRunningBulkAction || this._isDeleting}
                  >
                    ${localizeTerm(this, "merchelloCommon_moreActions", "More actions")}
                    <uui-symbol-expand></uui-symbol-expand>
                  </uui-button>
                  <uui-popover-container id="orders-bulk-more-actions" placement="bottom-end">
                    <div class="bulk-more-menu" role="menu">
                      ${canWrite && customStatuses.length > 0
                        ? html`
                            <uui-menu-item
                              label=${localizeTerm(this, "merchelloOrders_bulkCustomStatus", "Assign custom status")}
                              @click=${() => {
                                this._closeBulkMorePopover();
                                this._activeBulkPanel =
                                  this._activeBulkPanel === "customStatus" ? "none" : "customStatus";
                              }}
                            >
                              <uui-icon slot="icon" name="icon-tag"></uui-icon>
                            </uui-menu-item>
                          `
                        : nothing}
                      ${canWrite && hasUnarchivedSelected
                        ? html`
                            <uui-menu-item
                              label=${localizeTerm(this, "merchelloOrders_archiveOrders", "Archive orders")}
                              @click=${() => {
                                this._closeBulkMorePopover();
                                void this._handleBulkArchive(true);
                              }}
                            >
                              <uui-icon slot="icon" name="icon-box"></uui-icon>
                            </uui-menu-item>
                          `
                        : nothing}
                      ${canWrite && hasArchivedSelected
                        ? html`
                            <uui-menu-item
                              label=${localizeTerm(this, "merchelloOrders_unarchiveOrders", "Unarchive orders")}
                              @click=${() => {
                                this._closeBulkMorePopover();
                                void this._handleBulkArchive(false);
                              }}
                            >
                              <uui-icon slot="icon" name="icon-box-open"></uui-icon>
                            </uui-menu-item>
                          `
                        : nothing}
                      ${((canWrite && customStatuses.length > 0) ||
                        (canWrite && hasUnarchivedSelected) ||
                        (canWrite && hasArchivedSelected)) &&
                        (canWrite || canDelete)
                        ? html`<div class="bulk-more-divider"></div>`
                        : nothing}
                      ${canWrite
                        ? html`
                            <uui-menu-item
                              class="menu-item-danger"
                              label=${localizeTerm(this, "merchelloOrders_cancelOrders", "Cancel orders")}
                              @click=${() => {
                                this._closeBulkMorePopover();
                                this._activeBulkPanel = this._activeBulkPanel === "cancel" ? "none" : "cancel";
                              }}
                            >
                              <uui-icon slot="icon" name="icon-block"></uui-icon>
                            </uui-menu-item>
                          `
                        : nothing}
                      ${canDelete
                        ? html`
                            <uui-menu-item
                              class="menu-item-danger"
                              label=${localizeTerm(this, "merchelloOrders_deleteCount", "Delete (%0%)", count)}
                              @click=${() => {
                                this._closeBulkMorePopover();
                                void this._handleDeleteSelected();
                              }}
                            >
                              <uui-icon slot="icon" name="icon-trash"></uui-icon>
                            </uui-menu-item>
                          `
                        : nothing}
                    </div>
                  </uui-popover-container>
                `
              : nothing}
          </div>
        </div>

        ${this._activeBulkPanel === "tags"
          ? html`
              <div class="bulk-subpanel bulk-subpanel--tags">
                <div class="bulk-tag-field">
                  <label for="bulk-add-tags-input">
                    ${localizeTerm(this, "merchelloOrders_bulkAddTagsLabel", "Add tags")}
                  </label>
                  <merchello-tag-input
                    id="bulk-add-tags-input"
                    .tags=${this._bulkAddTags}
                    .suggestions=${availableTags}
                    placeholder=${localizeTerm(this, "merchelloOrders_bulkAddTagsPlaceholder", "Add tags, e.g. vip, rush")}
                    @tags-changed=${(e: CustomEvent<{ tags: string[] }>) => {
                      this._bulkAddTags = e.detail.tags;
                    }}
                  ></merchello-tag-input>
                </div>
                <div class="bulk-tag-field">
                  <label for="bulk-remove-tags-input">
                    ${localizeTerm(this, "merchelloOrders_bulkRemoveTagsLabel", "Remove tags")}
                  </label>
                  <merchello-tag-input
                    id="bulk-remove-tags-input"
                    .tags=${this._bulkRemoveTags}
                    .suggestions=${availableTags}
                    placeholder=${localizeTerm(this, "merchelloOrders_bulkRemoveTagsPlaceholder", "Remove tags...")}
                    @tags-changed=${(e: CustomEvent<{ tags: string[] }>) => {
                      this._bulkRemoveTags = e.detail.tags;
                    }}
                  ></merchello-tag-input>
                </div>
                <uui-button
                  compact
                  look="secondary"
                  label=${localizeTerm(this, "merchelloCommon_cancel", "Cancel")}
                  ?disabled=${this._isRunningBulkAction}
                  @click=${() => {
                    this._activeBulkPanel = "none";
                    this._bulkAddTags = [];
                    this._bulkRemoveTags = [];
                  }}
                >
                  ${localizeTerm(this, "merchelloCommon_cancel", "Cancel")}
                </uui-button>
                <uui-button
                  compact
                  look="primary"
                  color="positive"
                  label=${localizeTerm(this, "merchelloOrders_applyTags", "Apply tags")}
                  ?disabled=${this._isRunningBulkAction}
                  @click=${() => void this._handleBulkApplyTags()}
                >
                  ${localizeTerm(this, "merchelloOrders_applyTags", "Apply tags")}
                </uui-button>
              </div>
            `
          : nothing}

        ${this._activeBulkPanel === "customStatus"
          ? html`
              <div class="bulk-subpanel">
                <uui-select
                  label=${localizeTerm(this, "merchelloOrders_selectCustomStatus", "Custom status")}
                  .options=${[
                    {
                      name: localizeTerm(this, "merchelloOrders_chooseCustomStatusAction", "Choose an action..."),
                      value: "",
                      selected: !this._bulkCustomStatusId,
                      disabled: true,
                    },
                    {
                      name: localizeTerm(this, "merchelloOrders_clearCustomStatusOption", "Clear custom status"),
                      value: CLEAR_CUSTOM_STATUS_VALUE,
                      selected: this._bulkCustomStatusId === CLEAR_CUSTOM_STATUS_VALUE,
                    },
                    ...customStatuses.map((s) => ({
                      name: s.name,
                      value: s.id,
                      selected: this._bulkCustomStatusId === s.id,
                    })),
                  ]}
                  @change=${(e: Event) => (this._bulkCustomStatusId = (e.target as HTMLSelectElement).value)}
                ></uui-select>
                <uui-button
                  compact
                  look="secondary"
                  label=${localizeTerm(this, "merchelloCommon_cancel", "Cancel")}
                  ?disabled=${this._isRunningBulkAction}
                  @click=${() => {
                    this._activeBulkPanel = "none";
                    this._bulkCustomStatusId = "";
                  }}
                >
                  ${localizeTerm(this, "merchelloCommon_cancel", "Cancel")}
                </uui-button>
                <uui-button
                  compact
                  look="primary"
                  color="positive"
                  label=${localizeTerm(this, "merchelloOrders_applyCustomStatus", "Apply status")}
                  ?disabled=${this._isRunningBulkAction || !this._bulkCustomStatusId}
                  @click=${() => void this._handleBulkAssignCustomStatus()}
                >
                  ${localizeTerm(this, "merchelloOrders_applyCustomStatus", "Apply status")}
                </uui-button>
              </div>
            `
          : nothing}

        ${this._activeBulkPanel === "cancel"
          ? html`
              <div class="bulk-subpanel">
                <uui-input
                  label=${localizeTerm(this, "merchelloOrders_cancellationReason", "Cancellation reason")}
                  placeholder=${localizeTerm(this, "merchelloOrders_cancellationReasonPlaceholder", "Enter reason for cancelling selected orders...")}
                  .value=${this._bulkCancelReason}
                  @input=${(e: Event) => (this._bulkCancelReason = (e.target as HTMLInputElement).value)}
                ></uui-input>
                <uui-button
                  compact
                  look="secondary"
                  label=${localizeTerm(this, "merchelloCommon_cancel", "Cancel")}
                  ?disabled=${this._isRunningBulkAction}
                  @click=${() => {
                    this._activeBulkPanel = "none";
                    this._bulkCancelReason = "";
                  }}
                >
                  ${localizeTerm(this, "merchelloCommon_cancel", "Cancel")}
                </uui-button>
                <uui-button
                  compact
                  look="primary"
                  color="danger"
                  label=${localizeTerm(this, "merchelloOrders_confirmCancelOrders", "Cancel selected orders")}
                  ?disabled=${this._isRunningBulkAction || !this._bulkCancelReason.trim()}
                  @click=${() => void this._handleBulkCancel()}
                >
                  ${localizeTerm(this, "merchelloOrders_confirmCancelOrders", "Cancel selected orders")}
                </uui-button>
              </div>
            `
          : nothing}
      </div>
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
                  "Search orders by invoice #, PO #, name, postcode, or email...",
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
              <uui-select
                class="archive-filter-select"
                label=${localizeTerm(this, "merchelloOrders_archiveFilterLabel", "Archive view")}
                .options=${[
                  {
                    name: localizeTerm(this, "merchelloOrders_archiveFilterActive", "Active"),
                    value: "active",
                    selected: this._archivedFilter === "active",
                  },
                  {
                    name: localizeTerm(this, "merchelloOrders_archiveFilterArchived", "Archived"),
                    value: "archived",
                    selected: this._archivedFilter === "archived",
                  },
                  {
                    name: localizeTerm(this, "merchelloOrders_archiveFilterAll", "All (incl. archived)"),
                    value: "all",
                    selected: this._archivedFilter === "all",
                  },
                ]}
                @change=${(e: Event) => {
                  const val = (e.target as HTMLSelectElement).value as ArchiveViewFilter;
                  if (VALID_ARCHIVE_FILTERS.has(val)) {
                    this._applyFilterChange(() => (this._archivedFilter = val));
                  }
                }}
              ></uui-select>
              <uui-button
                look=${this._showFilters || this._getActiveFacetFilterCount() > 0 ? "primary" : "secondary"}
                label=${localizeTerm(this, "merchelloOrders_filtersButton", "Filters")}
                @click=${() => (this._showFilters = !this._showFilters)}
              >
                <uui-icon name="icon-filter"></uui-icon>
                ${this._getActiveFacetFilterCount() > 0
                  ? localizeTerm(this, "merchelloOrders_filtersCount", "Filters (%0%)", this._getActiveFacetFilterCount())
                  : localizeTerm(this, "merchelloOrders_filtersButton", "Filters")}
              </uui-button>
              ${this.#permissions.hasAll([MERCHELLO_PERMISSIONS.ordersRead, MERCHELLO_PERMISSIONS.customersExport])
                ? html`<uui-button look="secondary" label=${exportLabel} @click=${this._handleExport}>${exportLabel}</uui-button>`
                : nothing}
              ${this.#permissions.has(MERCHELLO_PERMISSIONS.ordersWrite)
                ? html`<uui-button look="primary" color="positive" label=${createOrderLabel} @click=${this._handleCreateOrder}>${createOrderLabel}</uui-button>`
                : nothing}
            </div>
          </div>

          ${this._renderAdvancedFilters()}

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

        ${this._renderActiveFilterChips()}

        ${this._renderBulkFailuresBanner()}

        <!-- Contextual Bulk Actions Toolbar -->
        ${this._renderBulkActionsBar()}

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

    .archive-filter-select {
      min-width: 130px;
    }

    .advanced-filters-panel {
      display: grid;
      grid-template-columns: repeat(auto-fill, minmax(175px, 1fr));
      gap: var(--uui-size-space-3);
      padding: var(--uui-size-space-4);
      background: var(--uui-color-surface);
      border: 1px solid var(--uui-color-border);
      border-radius: var(--uui-border-radius);
    }

    .filter-field {
      display: flex;
      flex-direction: column;
      gap: 4px;
    }

    .filter-field label {
      font-size: 0.75rem;
      font-weight: 600;
      color: var(--uui-color-text-alt);
    }

    .filter-field uui-select,
    .filter-field uui-input {
      width: 100%;
    }

    .active-filter-chips {
      display: flex;
      flex-wrap: wrap;
      align-items: center;
      gap: var(--uui-size-space-2);
    }

    .active-filter-chip {
      display: inline-flex;
      align-items: center;
      gap: var(--uui-size-space-2);
      padding: 4px 10px;
      border: 1px solid var(--uui-color-border);
      border-radius: 999px;
      background: var(--uui-color-surface);
      color: var(--uui-color-text);
      font-size: 0.75rem;
      line-height: 1.2;
    }

    .active-filter-chip-remove {
      display: inline-flex;
      align-items: center;
      justify-content: center;
      padding: 0;
      border: none;
      background: transparent;
      color: var(--uui-color-text-alt);
      cursor: pointer;
    }

    .active-filter-chip-remove:hover {
      color: var(--uui-color-danger);
    }

    .active-filter-chip-remove:focus-visible {
      outline: 2px solid var(--uui-color-focus);
      border-radius: 999px;
    }

    .active-filter-chip-remove uui-icon {
      font-size: 11px;
    }

    .bulk-failures-banner {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-2);
      padding: var(--uui-size-space-3) var(--uui-size-space-4);
      background: color-mix(in srgb, var(--uui-color-danger) 10%, var(--uui-color-surface));
      border: 1px solid var(--uui-color-danger);
      border-inline-start: 4px solid var(--uui-color-danger);
      border-radius: var(--uui-border-radius);
      font-size: 0.875rem;
    }

    .bulk-failures-header {
      display: flex;
      align-items: center;
      justify-content: space-between;
      gap: var(--uui-size-space-3);
    }

    .bulk-failures-title {
      display: inline-flex;
      align-items: center;
      gap: var(--uui-size-space-2);
      color: var(--uui-color-danger);
    }

    .bulk-failures-list {
      margin: 0;
      padding-inline-start: var(--uui-size-space-5);
      display: flex;
      flex-direction: column;
      gap: 2px;
      font-size: 0.8125rem;
      color: var(--uui-color-text);
    }

    .bulk-more-menu {
      background: var(--uui-color-surface);
      border: 1px solid var(--uui-color-border);
      border-radius: var(--uui-border-radius);
      box-shadow: var(--uui-shadow-depth-3);
      min-width: 210px;
      padding: var(--uui-size-space-2) 0;
    }

    .bulk-more-divider {
      height: 1px;
      background: var(--uui-color-border);
      margin: var(--uui-size-space-2) 0;
    }

    .menu-item-danger {
      color: var(--uui-color-danger);
    }

    .bulk-subpanel--tags {
      align-items: flex-end;
    }

    .bulk-tag-field {
      display: flex;
      flex-direction: column;
      gap: 4px;
      flex: 1 1 240px;
      min-width: 220px;
    }

    .bulk-tag-field label {
      font-size: 0.75rem;
      font-weight: 600;
      color: var(--uui-color-text-alt);
    }

    .muted {
      color: var(--uui-color-text-alt);
    }

    .filter-field--actions {
      justify-content: flex-end;
    }

    .bulk-actions-bar {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-3);
      padding: var(--uui-size-space-3) var(--uui-size-space-4);
      background: var(--uui-color-surface);
      border: 1px solid var(--uui-color-interactive);
      border-radius: var(--uui-border-radius);
    }

    .bulk-actions-row {
      display: flex;
      flex-wrap: wrap;
      align-items: center;
      justify-content: space-between;
      gap: var(--uui-size-space-3);
    }

    .bulk-selection-summary {
      display: inline-flex;
      align-items: center;
      gap: var(--uui-size-space-2);
      font-size: 0.875rem;
    }

    .bulk-action-buttons {
      display: flex;
      flex-wrap: wrap;
      align-items: center;
      gap: var(--uui-size-space-2);
    }

    .bulk-subpanel {
      display: flex;
      flex-wrap: wrap;
      align-items: center;
      gap: var(--uui-size-space-2);
      padding-top: var(--uui-size-space-2);
      border-top: 1px solid var(--uui-color-border);
    }

    .bulk-subpanel uui-input {
      min-width: 220px;
      flex: 1 1 220px;
    }

    .bulk-tag-suggestions {
      display: flex;
      flex-wrap: wrap;
      gap: 6px;
      width: 100%;
    }

    .suggestion-chip {
      padding: 2px 8px;
      border: 1px solid var(--uui-color-border);
      border-radius: 999px;
      background: var(--uui-color-surface-alt);
      color: var(--uui-color-text);
      font: inherit;
      font-size: 0.75rem;
      cursor: pointer;
    }

    .suggestion-chip:hover {
      border-color: var(--uui-color-interactive);
      color: var(--uui-color-interactive);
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
