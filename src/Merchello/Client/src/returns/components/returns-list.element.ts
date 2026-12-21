import { LitElement, html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { UMB_MODAL_MANAGER_CONTEXT } from "@umbraco-cms/backoffice/modal";
import type { UmbModalManagerContext } from "@umbraco-cms/backoffice/modal";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import { MerchelloApi } from "@api/merchello-api.js";
import { getStoreSettings } from "@api/store-settings.js";
import type { PaginationState, PageChangeEventDetail } from "@shared/types/pagination.types.js";
import "@shared/components/pagination.element.js";
import "@shared/components/merchello-empty-state.element.js";
import { collectionLayoutStyles } from "@shared/styles/collection-layout.styles.js";
import { merchelloTableStyles } from "@shared/styles/table.styles.js";
import { badgeStyles } from "@shared/styles/badge.styles.js";
import { formatNumber, formatShortDate } from "@shared/utils/formatting.js";
import {
  getOrderDetailHref,
  getReturnDetailHref,
  navigateToReturnDetail,
} from "@shared/utils/navigation.js";
import { ALL_STORES_TOKEN, MERCHELLO_STORE_CHANGED_EVENT } from "@stores/services/active-store.store.js";
import { MerchelloActiveStoreController } from "@stores/controllers/active-store.controller.js";
import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import { MerchelloPermissionsController } from "@permissions/controllers/permissions.controller.js";
import { localizeStatusLabel, localizeTerm } from "@localization/utils/localize.js";
import { MERCHELLO_CREATE_RETURN_MODAL } from "@returns/modals/create-return-modal.token.js";
import {
  ReturnStatus,
  ReturnType,
  type ReturnListItemDto,
  type ReturnQueryParams,
  type ReturnStatsDto,
} from "@returns/types/return.types.js";

type ReturnStatusTab =
  | "all"
  | "requested"
  | "approved"
  | "inTransit"
  | "received"
  | "completed"
  | "rejected"
  | "cancelled";

type SortColumn = "rmaNumber" | "status" | "dateRequested";

const VALID_TABS: ReadonlySet<ReturnStatusTab> = new Set([
  "all",
  "requested",
  "approved",
  "inTransit",
  "received",
  "completed",
  "rejected",
  "cancelled",
]);

const VALID_RETURN_TYPES: ReadonlySet<string> = new Set([
  String(ReturnType.Refund),
  String(ReturnType.Exchange),
  String(ReturnType.StoreCredit),
]);

@customElement("merchello-returns-list")
export class MerchelloReturnsListElement extends UmbElementMixin(LitElement) {
  @state() private _returns: ReturnListItemDto[] = [];
  @state() private _stats: ReturnStatsDto | null = null;
  @state() private _statsError = false;
  @state() private _isLoading = true;
  @state() private _errorMessage: string | null = null;
  @state() private _page = 1;
  @state() private _pageSize = 25;
  @state() private _totalItems = 0;
  @state() private _totalPages = 0;
  @state() private _activeTab: ReturnStatusTab = "all";
  @state() private _returnTypeFilter = "all";
  @state() private _searchTerm = "";
  @state() private _pendingSearchTerm = "";
  @state() private _sortBy: SortColumn = "dateRequested";
  @state() private _sortDirection: "asc" | "desc" = "desc";

  #searchTimer: number | null = null;
  #loadRequestId = 0;
  #statsRequestId = 0;
  #isConnected = false;
  #modalManager?: UmbModalManagerContext;
  #notificationContext?: UmbNotificationContext;
  #permissions = new MerchelloPermissionsController(this);
  #storeController = new MerchelloActiveStoreController(this);

  constructor() {
    super();
    this.consumeContext(UMB_MODAL_MANAGER_CONTEXT, (ctx) => {
      this.#modalManager = ctx;
    });
    this.consumeContext(UMB_NOTIFICATION_CONTEXT, (ctx) => {
      this.#notificationContext = ctx;
    });
  }

  #handleStoreChanged = (): void => {
    this._stats = null;
    this._statsError = false;
    this._returns = [];
    this._totalItems = 0;
    this._totalPages = 0;
    this._errorMessage = null;
    this._page = 1;
    void this._loadReturnsAndStats();
  };

  override connectedCallback(): void {
    super.connectedCallback();
    this.#isConnected = true;
    this._readQueryParams();
    window.addEventListener(MERCHELLO_STORE_CHANGED_EVENT, this.#handleStoreChanged);
    void this._initializeAndLoad();
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    this.#isConnected = false;
    window.removeEventListener(MERCHELLO_STORE_CHANGED_EVENT, this.#handleStoreChanged);
    if (this.#searchTimer) {
      window.clearTimeout(this.#searchTimer);
      this.#searchTimer = null;
    }
  }

  private get _canWrite(): boolean {
    return this.#permissions.has(MERCHELLO_PERMISSIONS.ordersWrite);
  }

  private get _showStoreColumn(): boolean {
    return (
      this.#storeController.isMultiStore &&
      this.#storeController.stores.length > 1 &&
      (this.#storeController.activeStoreId ?? "").toLowerCase() === ALL_STORES_TOKEN
    );
  }

  private _readQueryParams(): void {
    const params = new URLSearchParams(window.location.search);
    const tab = params.get("status") as ReturnStatusTab | null;
    if (tab && VALID_TABS.has(tab)) {
      this._activeTab = tab;
    }
    const type = params.get("type");
    if (type && VALID_RETURN_TYPES.has(type)) {
      this._returnTypeFilter = type;
    }
    const q = params.get("q");
    if (q) {
      this._searchTerm = q;
      this._pendingSearchTerm = q;
    }
    const sortBy = params.get("sortBy");
    if (sortBy === "rmaNumber" || sortBy === "status" || sortBy === "dateRequested") {
      this._sortBy = sortBy;
    }
    const sortDir = params.get("sortDir");
    if (sortDir === "asc" || sortDir === "desc") {
      this._sortDirection = sortDir;
    }
  }

  private _syncQueryParams(): void {
    const params = new URLSearchParams(window.location.search);
    if (this._activeTab !== "all") params.set("status", this._activeTab);
    else params.delete("status");

    if (this._returnTypeFilter !== "all") params.set("type", this._returnTypeFilter);
    else params.delete("type");

    if (this._searchTerm.trim()) params.set("q", this._searchTerm.trim());
    else params.delete("q");

    if (this._sortBy !== "dateRequested") params.set("sortBy", this._sortBy);
    else params.delete("sortBy");

    if (this._sortDirection !== "desc") params.set("sortDir", this._sortDirection);
    else params.delete("sortDir");

    const qs = params.toString();
    const nextUrl = `${window.location.pathname}${qs ? `?${qs}` : ""}${window.location.hash}`;
    window.history.replaceState(window.history.state, "", nextUrl);
  }

  private async _initializeAndLoad(): Promise<void> {
    const settings = await getStoreSettings();
    if (!this.#isConnected) return;
    this._pageSize = settings.defaultPaginationPageSize || 25;
    await this._loadReturnsAndStats();
  }

  private async _loadReturnsAndStats(): Promise<void> {
    await Promise.all([this._loadReturns(), this._loadStats()]);
  }

  private async _loadStats(): Promise<void> {
    const requestId = ++this.#statsRequestId;
    const { data, error } = await MerchelloApi.getReturnStats();
    if (!this.#isConnected || requestId !== this.#statsRequestId) return;
    if (error || !data) {
      console.warn("Failed to load return summary statistics:", error?.message);
      this._statsError = true;
      return;
    }
    this._statsError = false;
    this._stats = data;
  }

  private _mapTabToStatusFilter(tab: ReturnStatusTab): { status?: ReturnStatus; statuses?: ReturnStatus[] } {
    switch (tab) {
      case "requested":
        return { statuses: [ReturnStatus.Requested, ReturnStatus.Pending] };
      case "approved":
        return { status: ReturnStatus.Approved };
      case "inTransit":
        return { status: ReturnStatus.InTransit };
      case "received":
        return { statuses: [ReturnStatus.Received, ReturnStatus.Processing] };
      case "completed":
        return { status: ReturnStatus.Completed };
      case "rejected":
        return { status: ReturnStatus.Rejected };
      case "cancelled":
        return { status: ReturnStatus.Cancelled };
      default:
        return {};
    }
  }

  private get _hasActiveFilters(): boolean {
    return (
      this._activeTab !== "all" ||
      this._returnTypeFilter !== "all" ||
      this._searchTerm.trim().length > 0
    );
  }

  private _clearFilters(): void {
    this._activeTab = "all";
    this._returnTypeFilter = "all";
    this._searchTerm = "";
    this._pendingSearchTerm = "";
    this._page = 1;
    this._syncQueryParams();
    void this._loadReturns();
  }

  private async _loadReturns(): Promise<void> {
    const requestId = ++this.#loadRequestId;
    this._isLoading = true;
    this._errorMessage = null;

    const statusFilter = this._mapTabToStatusFilter(this._activeTab);
    const params: ReturnQueryParams = {
      page: this._page,
      pageSize: this._pageSize,
      ...statusFilter,
      returnType:
        this._returnTypeFilter && this._returnTypeFilter !== "all"
          ? (Number(this._returnTypeFilter) as ReturnType)
          : undefined,
      search: this._searchTerm.trim() || undefined,
      sortBy: this._sortBy,
      sortDirection: this._sortDirection,
    };

    const { data, error } = await MerchelloApi.getReturns(params);
    if (!this.#isConnected || requestId !== this.#loadRequestId) return;

    if (error || !data) {
      this._errorMessage =
        error?.message ||
        localizeTerm(this, "merchelloReturns_failedToLoadReturns", "Failed to load returns.");
      this._returns = [];
      this._totalItems = 0;
      this._totalPages = 0;
      this._isLoading = false;
      return;
    }

    this._returns = data.items;
    this._totalItems = data.totalItems;
    this._totalPages = data.totalPages;
    this._isLoading = false;
  }

  private _handleTabChange(tab: ReturnStatusTab): void {
    if (this._activeTab === tab) return;
    this._activeTab = tab;
    this._page = 1;
    this._syncQueryParams();
    void this._loadReturns();
  }

  private _handleSearchInput(e: Event): void {
    const value = (e.target as HTMLInputElement).value;
    this._pendingSearchTerm = value;
    if (this.#searchTimer) {
      window.clearTimeout(this.#searchTimer);
    }
    this.#searchTimer = window.setTimeout(() => {
      this.#searchTimer = null;
      this._searchTerm = this._pendingSearchTerm;
      this._page = 1;
      this._syncQueryParams();
      void this._loadReturns();
    }, 300);
  }

  private _handleTypeFilterChange(e: Event): void {
    this._returnTypeFilter = (e.target as HTMLSelectElement).value;
    this._page = 1;
    this._syncQueryParams();
    void this._loadReturns();
  }

  private _handleSort(column: SortColumn): void {
    if (this._sortBy === column) {
      this._sortDirection = this._sortDirection === "asc" ? "desc" : "asc";
    } else {
      this._sortBy = column;
      this._sortDirection = column === "dateRequested" ? "desc" : "asc";
    }
    this._page = 1;
    this._syncQueryParams();
    void this._loadReturns();
  }

  private _handlePageChange(e: CustomEvent<PageChangeEventDetail>): void {
    this._page = e.detail.page;
    void this._loadReturns();
  }

  private async _openCreateReturnModal(): Promise<void> {
    if (!this.#modalManager || !this._canWrite) return;
    const modal = this.#modalManager.open(this, MERCHELLO_CREATE_RETURN_MODAL, {
      data: {},
    });

    try {
      const value = await modal.onSubmit();
      if (value?.created && value.returnData) {
        this.#notificationContext?.peek("positive", {
          data: {
            headline: localizeTerm(this, "merchelloReturns_createdHeadline", "Return Created"),
            message: localizeTerm(
              this,
              "merchelloReturns_createdMessage",
              "Return %0% has been created.",
              value.returnData.rmaNumber,
            ),
          },
        });
        navigateToReturnDetail(value.returnData.id);
      }
    } catch {
      // Cancelled
    }
  }

  private _isAnchorClick(e: Event): boolean {
    return e
      .composedPath()
      .some((node) => node instanceof HTMLElement && Boolean(node.closest?.("a, uui-button, button, input")));
  }

  private _handleRowClick(e: MouseEvent, id: string): void {
    if (this._isAnchorClick(e)) {
      return;
    }
    navigateToReturnDetail(id);
  }

  private _handleRowKeyDown(e: KeyboardEvent, id: string): void {
    if (this._isAnchorClick(e)) {
      return;
    }
    if (e.key === "Enter" || e.key === " ") {
      e.preventDefault();
      navigateToReturnDetail(id);
    }
  }

  private _getReturnTypeLabel(type: ReturnType, fallback: string): string {
    switch (type) {
      case ReturnType.Refund:
        return localizeTerm(this, "merchelloReturns_typeRefundShort", "Refund");
      case ReturnType.Exchange:
        return localizeTerm(this, "merchelloReturns_typeExchange", "Exchange");
      case ReturnType.StoreCredit:
        return localizeTerm(this, "merchelloReturns_typeStoreCreditShort", "Store Credit");
      default:
        return fallback;
    }
  }

  private _getTabCount(tab: ReturnStatusTab): number | null {
    if (!this._stats) return null;
    switch (tab) {
      case "all":
        return this._stats.totalCount;
      case "requested":
        return this._stats.requestedCount;
      case "approved":
        return this._stats.approvedCount;
      case "inTransit":
        return this._stats.inTransitCount;
      case "received":
        return this._stats.receivedCount;
      case "completed":
        return this._stats.completedCount;
      case "rejected":
        return this._stats.rejectedCount;
      case "cancelled":
        return this._stats.cancelledCount;
    }
  }

  private _renderSortableHeader(column: SortColumn, label: string) {
    const isActive = this._sortBy === column;
    const ariaSort = isActive ? (this._sortDirection === "asc" ? "ascending" : "descending") : "none";
    return html`
      <uui-table-head-cell aria-sort=${ariaSort}>
        <button type="button" class="sort-btn" @click=${() => this._handleSort(column)}>
          <span>${label}</span>
          <span class="sort-indicator" aria-hidden="true">
            ${isActive ? (this._sortDirection === "asc" ? "↑" : "↓") : "↕"}
          </span>
        </button>
      </uui-table-head-cell>
    `;
  }

  private _renderStatsBar() {
    if (this._statsError && !this._stats) {
      return html`
        <div class="stats-degraded" role="status">
          <uui-icon name="icon-alert"></uui-icon>
          <span>
            ${localizeTerm(
              this,
              "merchelloReturns_statsUnavailableNotice",
              "Summary KPI totals are temporarily unavailable.",
            )}
          </span>
        </div>
      `;
    }
    if (!this._stats) return nothing;
    const stats = this._stats;

    return html`
      <div class="kpi-grid">
        <button
          type="button"
          class="kpi-card ${this._activeTab === "requested" ? "active" : ""}"
          @click=${() => this._handleTabChange("requested")}
        >
          <span class="kpi-label">${localizeTerm(this, "merchelloReturns_kpiPendingReview", "Pending Review")}</span>
          <strong class="kpi-value">${formatNumber(stats.requestedCount)}</strong>
        </button>
        <button
          type="button"
          class="kpi-card ${this._activeTab === "inTransit" ? "active" : ""}"
          @click=${() => this._handleTabChange("inTransit")}
        >
          <span class="kpi-label">${localizeTerm(this, "merchelloReturns_kpiInTransit", "In Transit")}</span>
          <strong class="kpi-value">${formatNumber(stats.inTransitCount)}</strong>
        </button>
        <button
          type="button"
          class="kpi-card ${this._activeTab === "received" ? "active" : ""}"
          @click=${() => this._handleTabChange("received")}
        >
          <span class="kpi-label">${localizeTerm(this, "merchelloReturns_kpiAwaitingSettlement", "Awaiting Settlement")}</span>
          <strong class="kpi-value">${formatNumber(stats.receivedCount)}</strong>
        </button>
        <button
          type="button"
          class="kpi-card ${this._activeTab === "completed" ? "active" : ""}"
          @click=${() => this._handleTabChange("completed")}
        >
          <span class="kpi-label">${localizeTerm(this, "merchelloReturns_kpiTotalSettled", "Total Settled")}</span>
          <strong class="kpi-value">${stats.formattedTotalRefunded}</strong>
        </button>
      </div>
    `;
  }

  override render() {
    const typeOptions = [
      {
        name: localizeTerm(this, "merchelloReturns_allTypes", "All Types"),
        value: "all",
        selected: this._returnTypeFilter === "all",
      },
      {
        name: localizeTerm(this, "merchelloReturns_typeRefundShort", "Refund"),
        value: String(ReturnType.Refund),
        selected: this._returnTypeFilter === String(ReturnType.Refund),
      },
      {
        name: localizeTerm(this, "merchelloReturns_typeStoreCreditShort", "Store Credit"),
        value: String(ReturnType.StoreCredit),
        selected: this._returnTypeFilter === String(ReturnType.StoreCredit),
      },
      {
        name: localizeTerm(this, "merchelloReturns_typeExchange", "Exchange"),
        value: String(ReturnType.Exchange),
        selected: this._returnTypeFilter === String(ReturnType.Exchange),
      },
    ];

    const paginationState: PaginationState = {
      page: this._page,
      pageSize: this._pageSize,
      totalItems: this._totalItems,
      totalPages: this._totalPages,
    };

    const tabs: Array<{ key: ReturnStatusTab; label: string }> = [
      { key: "all", label: localizeTerm(this, "merchelloCommon_all", "All") },
      { key: "requested", label: localizeTerm(this, "merchelloStatus_requested", "Requested") },
      { key: "approved", label: localizeTerm(this, "merchelloStatus_approved", "Approved") },
      { key: "inTransit", label: localizeTerm(this, "merchelloStatus_inTransit", "In Transit") },
      { key: "received", label: localizeTerm(this, "merchelloStatus_received", "Received") },
      { key: "completed", label: localizeTerm(this, "merchelloStatus_completed", "Completed") },
      { key: "rejected", label: localizeTerm(this, "merchelloStatus_rejected", "Rejected") },
      { key: "cancelled", label: localizeTerm(this, "merchelloStatus_cancelled", "Cancelled") },
    ];

    const showStoreCol = this._showStoreColumn;
    const createReturnLabel = localizeTerm(this, "merchelloReturns_createReturnButton", "Create Return");

    return html`
      <umb-body-layout header-fit-height main-no-padding>
        <div class="returns-container layout-container">
          ${this._renderStatsBar()}

          <div class="filters">
            <div class="filters-top">
              <div class="search-box">
                <uui-input
                  type="search"
                  label=${localizeTerm(this, "merchelloReturns_searchAria", "Search returns")}
                  placeholder=${localizeTerm(
                    this,
                    "merchelloReturns_searchPlaceholder",
                    "Search by RMA, invoice, tracking, or customer...",
                  )}
                  .value=${this._pendingSearchTerm}
                  @input=${this._handleSearchInput}
                >
                  <uui-icon name="icon-search" slot="prepend"></uui-icon>
                </uui-input>
              </div>
              <uui-select
                class="type-filter"
                label=${localizeTerm(this, "merchelloReturns_filterByTypeAria", "Filter by resolution type")}
                .options=${typeOptions}
                @change=${this._handleTypeFilterChange}
              ></uui-select>
              <div class="header-actions">
                <uui-button
                  look="secondary"
                  compact
                  label=${localizeTerm(this, "merchelloCommon_refresh", "Refresh")}
                  title=${localizeTerm(this, "merchelloCommon_refresh", "Refresh")}
                  @click=${() => void this._loadReturnsAndStats()}
                >
                  <uui-icon name="icon-refresh"></uui-icon>
                </uui-button>
                ${this._canWrite
                  ? html`
                      <uui-button
                        look="primary"
                        color="positive"
                        label=${createReturnLabel}
                        @click=${() => void this._openCreateReturnModal()}
                      >
                        <uui-icon name="icon-add"></uui-icon>
                        ${createReturnLabel}
                      </uui-button>
                    `
                  : nothing}
              </div>
            </div>

            <uui-tab-group class="tabs">
              ${tabs.map((t) => {
                const count = this._getTabCount(t.key);
                return html`
                  <uui-tab
                    label=${t.label}
                    ?active=${this._activeTab === t.key}
                    @click=${() => this._handleTabChange(t.key)}
                  >
                    <span class="tab-label-row">
                      <span>${t.label}</span>
                      ${count !== null && count > 0
                        ? html`<span class="tab-count">${formatNumber(count)}</span>`
                        : nothing}
                    </span>
                  </uui-tab>
                `;
              })}
            </uui-tab-group>
          </div>

          ${this._errorMessage
            ? html`
                <div class="error-banner" role="alert">
                  <uui-icon name="icon-alert"></uui-icon>
                  <span>${this._errorMessage}</span>
                  <uui-button
                    compact
                    look="secondary"
                    label=${localizeTerm(this, "merchelloCommon_retry", "Retry")}
                    @click=${() => void this._loadReturnsAndStats()}
                  >
                    ${localizeTerm(this, "merchelloCommon_retry", "Retry")}
                  </uui-button>
                </div>
              `
            : nothing}

          ${this._isLoading
            ? html`<div class="loading"><uui-loader></uui-loader></div>`
            : this._returns.length === 0
              ? this._hasActiveFilters
                ? html`
                    <merchello-empty-state
                      icon="icon-search"
                      headline=${localizeTerm(this, "merchelloReturns_noMatchingReturnsHeadline", "No matching returns")}
                      message=${localizeTerm(
                        this,
                        "merchelloReturns_noMatchingReturnsMessage",
                        "No returns match your current filters or search query. Try adjusting or clearing your filters.",
                      )}
                    >
                      <uui-button
                        slot="actions"
                        look="secondary"
                        label=${localizeTerm(this, "merchelloReturns_clearFiltersButton", "Clear filters")}
                        @click=${this._clearFilters}
                      >
                        ${localizeTerm(this, "merchelloReturns_clearFiltersButton", "Clear filters")}
                      </uui-button>
                    </merchello-empty-state>
                  `
                : html`
                    <merchello-empty-state
                      icon="icon-undo"
                      headline=${localizeTerm(this, "merchelloReturns_noReturnsFound", "No returns found")}
                      message=${localizeTerm(
                        this,
                        "merchelloReturns_noReturnsDescription",
                        "Customer return requests and staff-initiated RMAs will appear here. You can also create a return from any order detail page.",
                      )}
                    >
                      ${this._canWrite
                        ? html`
                            <uui-button
                              slot="actions"
                              look="primary"
                              color="positive"
                              label=${createReturnLabel}
                              @click=${() => void this._openCreateReturnModal()}
                            >
                              <uui-icon name="icon-add"></uui-icon>
                              ${createReturnLabel}
                            </uui-button>
                          `
                        : nothing}
                    </merchello-empty-state>
                  `
              : html`
                  <div class="table-container">
                    <uui-table>
                      <uui-table-head>
                        ${this._renderSortableHeader("rmaNumber", localizeTerm(this, "merchelloReturns_colRma", "RMA"))}
                        <uui-table-head-cell>${localizeTerm(this, "merchelloReturns_colOrder", "Order")}</uui-table-head-cell>
                        ${showStoreCol
                          ? html`<uui-table-head-cell>${localizeTerm(this, "merchelloCommon_store", "Store")}</uui-table-head-cell>`
                          : nothing}
                        <uui-table-head-cell>${localizeTerm(this, "merchelloReturns_colCustomer", "Customer")}</uui-table-head-cell>
                        <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_type", "Type")}</uui-table-head-cell>
                        ${this._renderSortableHeader("status", localizeTerm(this, "merchelloCommon_status", "Status"))}
                        <uui-table-head-cell class="numeric-col">${localizeTerm(this, "merchelloReturns_colItems", "Items")}</uui-table-head-cell>
                        <uui-table-head-cell class="numeric-col">${localizeTerm(this, "merchelloReturns_colRefundAmount", "Refund")}</uui-table-head-cell>
                        ${this._renderSortableHeader("dateRequested", localizeTerm(this, "merchelloReturns_colRequested", "Requested"))}
                      </uui-table-head>
                      ${this._returns.map(
                        (ret) => html`
                          <uui-table-row
                            class="clickable"
                            tabindex="0"
                            @click=${(e: MouseEvent) => this._handleRowClick(e, ret.id)}
                            @keydown=${(e: KeyboardEvent) => this._handleRowKeyDown(e, ret.id)}
                          >
                            <uui-table-cell class="nowrap-col">
                              <a class="rma-link" href=${getReturnDetailHref(ret.id)}>${ret.rmaNumber}</a>
                            </uui-table-cell>
                            <uui-table-cell class="nowrap-col">
                              <a class="order-link" href=${getOrderDetailHref(ret.invoiceId)}>
                                ${ret.invoiceNumber || "—"}
                              </a>
                            </uui-table-cell>
                            ${showStoreCol
                              ? html`
                                  <uui-table-cell class="nowrap-col">
                                    ${ret.storeName
                                      ? html`<uui-tag look="secondary">${ret.storeName}</uui-tag>`
                                      : "—"}
                                  </uui-table-cell>
                                `
                              : nothing}
                            <uui-table-cell>
                              <div class="customer-name">
                                ${ret.customerName || localizeTerm(this, "merchelloCommon_unknown", "Unknown")}
                              </div>
                              ${ret.customerEmail ? html`<div class="sub-text">${ret.customerEmail}</div>` : nothing}
                            </uui-table-cell>
                            <uui-table-cell class="nowrap-col">
                              ${this._getReturnTypeLabel(ret.returnType, ret.returnTypeLabel)}
                            </uui-table-cell>
                            <uui-table-cell class="nowrap-col">
                              <span class="badge ${ret.statusCssClass}">
                                ${localizeStatusLabel(this, ret.statusLabel)}
                              </span>
                            </uui-table-cell>
                            <uui-table-cell class="numeric-col">${formatNumber(ret.itemCount)}</uui-table-cell>
                            <uui-table-cell class="numeric-col"><strong>${ret.formattedRefundAmount}</strong></uui-table-cell>
                            <uui-table-cell class="nowrap-col">${formatShortDate(ret.dateRequested)}</uui-table-cell>
                          </uui-table-row>
                        `,
                      )}
                    </uui-table>
                  </div>

                  <merchello-pagination
                    .state=${paginationState}
                    @page-change=${this._handlePageChange}
                  ></merchello-pagination>
                `}
        </div>
      </umb-body-layout>
    `;
  }

  static override readonly styles = [
    collectionLayoutStyles,
    merchelloTableStyles,
    badgeStyles,
    css`
      .kpi-grid {
        display: grid;
        grid-template-columns: repeat(auto-fit, minmax(170px, 1fr));
        gap: var(--uui-size-space-3);
      }

      .kpi-card {
        display: flex;
        flex-direction: column;
        align-items: flex-start;
        gap: 4px;
        padding: var(--uui-size-space-3) var(--uui-size-space-4);
        background: var(--uui-color-surface);
        border: 1px solid var(--uui-color-border);
        border-radius: var(--uui-border-radius);
        cursor: pointer;
        text-align: start;
        font: inherit;
        transition: border-color 0.15s ease, background-color 0.15s ease;
      }

      .kpi-card:hover {
        background: var(--uui-color-surface-emphasis);
        border-color: var(--uui-color-border-emphasis);
      }

      .kpi-card.active {
        border-color: var(--uui-color-interactive);
        border-inline-start: 3px solid var(--uui-color-interactive);
      }

      .kpi-label {
        font-size: 0.78rem;
        font-weight: 600;
        color: var(--uui-color-text-alt);
      }

      .kpi-value {
        font-size: 1.35rem;
        font-weight: 700;
        font-variant-numeric: tabular-nums;
        color: var(--uui-color-text);
      }

      .type-filter {
        min-width: 180px;
      }

      .tab-label-row {
        display: inline-flex;
        align-items: center;
        gap: 6px;
        white-space: nowrap;
      }

      .tab-count {
        display: inline-flex;
        align-items: center;
        justify-content: center;
        padding: 0 6px;
        min-width: 18px;
        height: 18px;
        border-radius: 999px;
        font-size: 0.7rem;
        font-weight: 600;
        font-variant-numeric: tabular-nums;
        background: var(--uui-color-surface-alt);
        color: var(--uui-color-text-alt);
      }

      .rma-link,
      .order-link {
        color: var(--uui-color-interactive);
        text-decoration: none;
        font-weight: 600;
      }

      .rma-link:hover,
      .order-link:hover {
        text-decoration: underline;
      }

      .customer-name {
        font-weight: 500;
        color: var(--uui-color-text);
      }

      .sub-text {
        font-size: 0.78rem;
        color: var(--uui-color-text-alt);
      }

      .loading {
        display: flex;
        justify-content: center;
        padding: var(--uui-size-layout-2);
      }

      .error-banner {
        display: flex;
        align-items: center;
        gap: var(--uui-size-space-3);
        padding: var(--uui-size-space-3) var(--uui-size-space-4);
        border-radius: var(--uui-border-radius);
        background: var(--uui-color-danger-standalone);
        color: var(--uui-color-danger-contrast);
      }

      .stats-degraded {
        display: flex;
        align-items: center;
        gap: var(--uui-size-space-2);
        padding: var(--uui-size-space-2) var(--uui-size-space-3);
        border-radius: var(--uui-border-radius);
        background: var(--uui-color-surface-alt);
        border: 1px solid var(--uui-color-border);
        color: var(--uui-color-text-alt);
        font-size: 0.8125rem;
      }
    `,
  ];
}

export default MerchelloReturnsListElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-returns-list": MerchelloReturnsListElement;
  }
}
