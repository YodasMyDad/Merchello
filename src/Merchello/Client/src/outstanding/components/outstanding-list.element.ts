import { LitElement, html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { UMB_MODAL_MANAGER_CONTEXT } from "@umbraco-cms/backoffice/modal";
import type { UmbModalManagerContext } from "@umbraco-cms/backoffice/modal";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import type { OrderListItemDto } from "@orders/types/order.types.js";
import type { OutstandingInvoicesQueryParams } from "@outstanding/types/outstanding.types.js";
import { MerchelloApi } from "@api/merchello-api.js";
import { getStoreSettings } from "@api/store-settings.js";
import { formatCalendarDay, formatCurrency, formatNumber } from "@shared/utils/formatting.js";
import type { PaginationState, PageChangeEventDetail } from "@shared/types/pagination.types.js";
import {
  MERCHELLO_MARK_AS_PAID_MODAL,
  type MarkAsPaidModalValue,
  type MarkAsPaidResponse,
} from "@outstanding/modals/mark-as-paid-modal.token.js";
import { MerchelloFollowedModalController } from "@orders/utils/followed-modal.controller.js";
import { getOrderDetailHref, navigateToOrderDetail } from "@shared/utils/navigation.js";
import "@shared/components/pagination.element.js";
import "@shared/components/merchello-empty-state.element.js";
import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import { MerchelloPermissionsController } from "@permissions/controllers/permissions.controller.js";
import { MERCHELLO_STORE_CHANGED_EVENT } from "@stores/services/active-store.store.js";
import { collectionLayoutStyles } from "@shared/styles/collection-layout.styles.js";
import { merchelloTableStyles } from "@shared/styles/table.styles.js";
import { badgeStyles } from "@shared/styles/badge.styles.js";
import { localizeStatusLabel, localizeTerm } from "@localization/utils/localize.js";

type FilterTab = "all" | "overdue" | "dueThisWeek" | "dueThisMonth";
type OutstandingSortBy = NonNullable<OutstandingInvoicesQueryParams["sortBy"]>;
type OutstandingSortDirection = NonNullable<OutstandingInvoicesQueryParams["sortDirection"]>;

const VALID_TABS = new Set<FilterTab>(["all", "overdue", "dueThisWeek", "dueThisMonth"]);
const VALID_SORT_BY = new Set<OutstandingSortBy>(["dueDate", "total", "customer", "invoiceNumber"]);

@customElement("merchello-outstanding-list")
export class MerchelloOutstandingListElement extends UmbElementMixin(LitElement) {
  @state() private _invoices: OrderListItemDto[] = [];
  @state() private _isLoading = true;
  @state() private _errorMessage: string | null = null;
  @state() private _page = 1;
  @state() private _pageSize = 50;
  @state() private _totalItems = 0;
  @state() private _totalPages = 0;
  @state() private _activeTab: FilterTab = "all";
  @state() private _accountCustomersOnly = false;
  @state() private _customerId: string | null = null;
  @state() private _customerFilterName: string | null = null;
  @state() private _sortBy: OutstandingSortBy = "dueDate";
  @state() private _sortDirection: OutstandingSortDirection = "asc";
  @state() private _selectedInvoiceIds: Set<string> = new Set();
  @state() private _currencyCode = "USD";
  @state() private _searchTerm = "";
  @state() private _pendingSearchTerm = "";

  #dialog = new MerchelloFollowedModalController(this);
  #modalManager?: UmbModalManagerContext;
  #notificationContext?: UmbNotificationContext;
  #permissions = new MerchelloPermissionsController(this);
  #isConnected = false;
  #loadRequestId = 0;
  #customerLookupRequestId = 0;
  #searchDebounceTimer: ReturnType<typeof setTimeout> | null = null;
  #onStoreChanged = (): void => {
    if (this.#isConnected) {
      this._customerId = null;
      this._customerFilterName = null;
      this.#customerLookupRequestId++;
      this._invoices = [];
      this._page = 1;
      this._selectedInvoiceIds = new Set();
      void this._initializeAndLoad();
    }
  };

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
    window.addEventListener(MERCHELLO_STORE_CHANGED_EVENT, this.#onStoreChanged);
    this._readStateFromUrl();
    this._initializeAndLoad();
  }

  private _readStateFromUrl(): void {
    const params = new URLSearchParams(window.location.search);

    const customerId = params.get("customerId")?.trim();
    if (customerId) {
      this._customerId = customerId;
    }

    const accountOnly = params.get("accountCustomersOnly");
    if (accountOnly === "false") {
      this._accountCustomersOnly = false;
    } else if (accountOnly === "true") {
      this._accountCustomersOnly = true;
    }

    const tab = params.get("tab") as FilterTab | null;
    if (tab && VALID_TABS.has(tab)) {
      this._activeTab = tab;
    }

    const search = params.get("search");
    if (search) {
      this._searchTerm = search;
      this._pendingSearchTerm = search;
    }

    const sortBy = params.get("sortBy") as OutstandingSortBy | null;
    if (sortBy && VALID_SORT_BY.has(sortBy)) {
      this._sortBy = sortBy;
    }

    const sortDirection = params.get("sortDirection");
    if (sortDirection === "asc" || sortDirection === "desc") {
      this._sortDirection = sortDirection;
    }

    const pageParam = Number.parseInt(params.get("page") ?? "", 10);
    if (Number.isFinite(pageParam) && pageParam >= 1) {
      this._page = pageParam;
    }
  }

  private _syncStateToUrl(): void {
    const params = new URLSearchParams();

    if (this._customerId) {
      params.set("customerId", this._customerId);
    }
    if (this._accountCustomersOnly) {
      params.set("accountCustomersOnly", "true");
    }
    if (this._activeTab !== "all") {
      params.set("tab", this._activeTab);
    }
    if (this._searchTerm.trim()) {
      params.set("search", this._searchTerm.trim());
    }
    if (this._sortBy !== "dueDate") {
      params.set("sortBy", this._sortBy);
    }
    if (this._sortDirection !== "asc") {
      params.set("sortDirection", this._sortDirection);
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

  override disconnectedCallback(): void {
    window.removeEventListener(MERCHELLO_STORE_CHANGED_EVENT, this.#onStoreChanged);
    super.disconnectedCallback();
    this.#isConnected = false;
    if (this.#searchDebounceTimer) {
      clearTimeout(this.#searchDebounceTimer);
      this.#searchDebounceTimer = null;
    }
  }

  private async _initializeAndLoad(): Promise<void> {
    const settings = await getStoreSettings();
    if (!this.#isConnected) return;
    this._pageSize = settings.defaultPaginationPageSize;
    this._currencyCode = settings.currencyCode;
    this._loadInvoices();
  }

  private _buildQueryParams(): OutstandingInvoicesQueryParams {
    const params: OutstandingInvoicesQueryParams = {
      page: this._page,
      pageSize: this._pageSize,
      accountCustomersOnly: this._accountCustomersOnly,
      sortBy: this._sortBy,
      sortDirection: this._sortDirection,
    };

    if (this._customerId) {
      params.customerId = this._customerId;
    }

    const search = this._searchTerm.trim();
    if (search.length > 0) {
      params.search = search;
    }

    if (this._activeTab === "overdue") {
      params.overdueOnly = true;
    } else if (this._activeTab === "dueThisWeek") {
      // "Due this week" should not include already overdue invoices.
      params.overdueOnly = false;
      params.dueWithinDays = 7;
    } else if (this._activeTab === "dueThisMonth") {
      // "Due this month" should not include already overdue invoices.
      params.overdueOnly = false;
      params.dueWithinDays = 30;
    }

    return params;
  }

  private async _loadInvoices(): Promise<void> {
    const requestId = ++this.#loadRequestId;
    this._isLoading = true;
    this._errorMessage = null;
    this._syncStateToUrl();

    const { data, error } = await MerchelloApi.getOutstandingInvoices(this._buildQueryParams());

    if (!this.#isConnected || requestId !== this.#loadRequestId) return;

    if (error) {
      this._errorMessage = error.message;
      this._isLoading = false;
      return;
    }

    if (data) {
      this._invoices = data.items;
      this._totalItems = data.totalItems;
      this._totalPages = data.totalPages;

      if (this._customerId && !this._customerFilterName) {
        const matchedName = data.items.find((invoice) => invoice.customerName?.trim())?.customerName?.trim();
        if (matchedName) {
          this._customerFilterName = matchedName;
        } else if (this.#permissions.has(MERCHELLO_PERMISSIONS.customersRead)) {
          void this._loadCustomerFilterName(this._customerId);
        }
      }

      const visibleIds = new Set(data.items.map((invoice) => invoice.id));
      this._selectedInvoiceIds = new Set(
        Array.from(this._selectedInvoiceIds).filter((id) => visibleIds.has(id))
      );
    }

    this._isLoading = false;
  }

  private async _loadCustomerFilterName(customerId: string): Promise<void> {
    const requestId = ++this.#customerLookupRequestId;
    const { data, error } = await MerchelloApi.getCustomer(customerId);
    if (!this.#isConnected || requestId !== this.#customerLookupRequestId || this._customerId !== customerId) {
      return;
    }
    if (error || !data) return;

    const fullName = [data.firstName, data.lastName].filter(Boolean).join(" ").trim();
    this._customerFilterName = fullName || data.email?.trim() || null;
  }

  private _getPaginationState(): PaginationState {
    return {
      page: this._page,
      pageSize: this._pageSize,
      totalItems: this._totalItems,
      totalPages: this._totalPages,
    };
  }

  private _hasActiveFilters(): boolean {
    return (
      this._activeTab !== "all" ||
      this._searchTerm.trim().length > 0 ||
      this._accountCustomersOnly ||
      this._customerId !== null
    );
  }

  private _handleClearCustomerFilter(): void {
    this._customerId = null;
    this._customerFilterName = null;
    this.#customerLookupRequestId++;
    this._page = 1;
    this._selectedInvoiceIds = new Set();
    this._loadInvoices();
  }

  private _handleClearAllFilters(): void {
    if (this.#searchDebounceTimer) {
      clearTimeout(this.#searchDebounceTimer);
      this.#searchDebounceTimer = null;
    }
    this._activeTab = "all";
    this._accountCustomersOnly = false;
    this._customerId = null;
    this._customerFilterName = null;
    this.#customerLookupRequestId++;
    this._pendingSearchTerm = "";
    this._searchTerm = "";
    this._page = 1;
    this._selectedInvoiceIds = new Set();
    this._loadInvoices();
  }

  private _handleSortClick(column: OutstandingSortBy): void {
    if (this._sortBy === column) {
      this._sortDirection = this._sortDirection === "asc" ? "desc" : "asc";
    } else {
      this._sortBy = column;
      this._sortDirection = column === "total" ? "desc" : "asc";
    }
    this._page = 1;
    this._selectedInvoiceIds = new Set();
    this._loadInvoices();
  }

  private _isInteractiveClick(e: Event): boolean {
    const interactiveTags = new Set(["BUTTON", "UUI-BUTTON", "INPUT", "UUI-CHECKBOX"]);
    return e
      .composedPath()
      .some((node) => node instanceof HTMLElement && interactiveTags.has(node.tagName));
  }

  private _isAnchorClick(e: Event): boolean {
    return e
      .composedPath()
      .some((node) => node instanceof HTMLElement && node.tagName === "A");
  }

  private _handleTabClick(tab: FilterTab): void {
    if (this._activeTab === tab) return;
    this._activeTab = tab;
    this._page = 1;
    this._selectedInvoiceIds = new Set();
    this._loadInvoices();
  }

  private _handleAccountToggle(e: Event): void {
    const checked = Boolean((e.target as HTMLInputElement).checked);
    if (this._accountCustomersOnly === checked) return;
    this._accountCustomersOnly = checked;
    this._page = 1;
    this._selectedInvoiceIds = new Set();
    this._loadInvoices();
  }

  private _handleSearchInput(e: Event): void {
    this._pendingSearchTerm = (e.target as HTMLInputElement).value;

    if (this.#searchDebounceTimer) {
      clearTimeout(this.#searchDebounceTimer);
    }

    this.#searchDebounceTimer = setTimeout(() => {
      this._searchTerm = this._pendingSearchTerm;
      this._page = 1;
      this._selectedInvoiceIds = new Set();
      this._loadInvoices();
    }, 300);
  }

  private _handleSearchClear(): void {
    if (this.#searchDebounceTimer) {
      clearTimeout(this.#searchDebounceTimer);
      this.#searchDebounceTimer = null;
    }
    this._pendingSearchTerm = "";
    this._searchTerm = "";
    this._page = 1;
    this._selectedInvoiceIds = new Set();
    this._loadInvoices();
  }

  private _handlePageChange(e: CustomEvent<PageChangeEventDetail>): void {
    this._page = e.detail.page;
    this._selectedInvoiceIds = new Set();
    this._loadInvoices();
  }

  private _handleRetry(): void {
    this._loadInvoices();
  }

  private _handleSelectAll(e: Event): void {
    const checked = Boolean((e.target as HTMLInputElement).checked);
    this._selectedInvoiceIds = checked
      ? new Set(this._invoices.map((invoice) => invoice.id))
      : new Set();
  }

  private _handleSelectInvoice(invoiceId: string, e: Event): void {
    e.stopPropagation();
    const checked = Boolean((e.target as HTMLInputElement).checked);
    const next = new Set(this._selectedInvoiceIds);
    if (checked) {
      next.add(invoiceId);
    } else {
      next.delete(invoiceId);
    }
    this._selectedInvoiceIds = next;
  }

  private _handleRowClick(e: Event, invoice: OrderListItemDto): void {
    if (this._isAnchorClick(e)) return;
    if (this._isInteractiveClick(e)) return;
    navigateToOrderDetail(invoice.id);
  }

  private _handleRowKeyDown(e: KeyboardEvent, invoice: OrderListItemDto): void {
    if (e.key !== "Enter" && e.key !== " ") return;
    if (this._isInteractiveClick(e) || this._isAnchorClick(e)) return;
    e.preventDefault();
    navigateToOrderDetail(invoice.id);
  }

  private _getSelectedInvoices(): OrderListItemDto[] {
    return this._invoices.filter((invoice) => this._selectedInvoiceIds.has(invoice.id));
  }

  private _getSelectedTotalInfo(): {
    amount: number;
    currencyCode: string;
    isApproximate: boolean;
    hasUnconvertedMultiCurrency: boolean;
  } {
    const selected = this._getSelectedInvoices();
    if (selected.length === 0) {
      return {
        amount: 0,
        currencyCode: this._currencyCode,
        isApproximate: false,
        hasUnconvertedMultiCurrency: false,
      };
    }

    const currencyCodes = new Set(
      selected.map((inv) => (inv.currencyCode || this._currencyCode).toUpperCase())
    );

    // If all selected invoices share one currency, sum their exact presentment balance due in that currency
    if (currencyCodes.size === 1) {
      const sharedCurrency = Array.from(currencyCodes)[0];
      const exactTotal = selected.reduce((sum, inv) => sum + (inv.balanceDue ?? inv.total), 0);
      return {
        amount: exactTotal,
        currencyCode: sharedCurrency,
        isApproximate: false,
        hasUnconvertedMultiCurrency: false,
      };
    }

    // Mixed currencies: sum store-currency balance due equivalents where available
    let hasUnconverted = false;
    const storeTotal = selected.reduce((sum, inv) => {
      const invCode = (inv.currencyCode || this._currencyCode).toUpperCase();
      if (invCode === this._currencyCode.toUpperCase()) {
        return sum + (inv.balanceDue ?? inv.total);
      }
      if (inv.balanceDueInStoreCurrency != null) {
        return sum + inv.balanceDueInStoreCurrency;
      }
      if (inv.totalInStoreCurrency != null && inv.balanceDue == null) {
        return sum + inv.totalInStoreCurrency;
      }
      hasUnconverted = true;
      return sum;
    }, 0);

    return {
      amount: storeTotal,
      currencyCode: this._currencyCode,
      isApproximate: true,
      hasUnconvertedMultiCurrency: hasUnconverted,
    };
  }

  private async _handleMarkAsPaid(): Promise<void> {
    if (this._selectedInvoiceIds.size === 0) return;

    const selectedInvoices = this._getSelectedInvoices();
    const totalInfo = this._getSelectedTotalInfo();

    const followed = await this.#dialog.open<MarkAsPaidModalValue, MarkAsPaidResponse>((onRequest) =>
      this.#modalManager
        ?.open(this, MERCHELLO_MARK_AS_PAID_MODAL, {
          data: {
            invoices: selectedInvoices,
            currencyCode: totalInfo.currencyCode,
            storeCurrencyCode: this._currencyCode,
            totalBalanceDue: totalInfo.amount,
            isApproximate: totalInfo.isApproximate,
            hasUnconvertedMultiCurrency: totalInfo.hasUnconvertedMultiCurrency,
            onRequest,
          },
        })
        .onSubmit(),
    );
    if (!this.#isConnected || !followed?.response) return;

    const { value: result, errorMessage } = followed.response;
    if (!result) {
      if (followed.isAnswerUnseen) {
        this.#notificationContext?.peek("danger", {
          data: {
            headline: localizeTerm(this, "merchelloStatus_error", "Error"),
            message: errorMessage ?? localizeTerm(this, "merchelloCommon_errorOccurred", "An error occurred."),
          },
        });
      }
      this._loadInvoices();
      return;
    }

    const formattedSuccessCount = formatNumber(result.successCount);
    if (result.warnings && result.warnings.length > 0) {
      this.#notificationContext?.peek("warning", {
        data: {
          headline:
            result.successCount === 1
              ? localizeTerm(
                  this,
                  "merchelloOutstanding_markedWithWarningsSingular",
                  "Marked %0% invoice as paid with warnings",
                  formattedSuccessCount,
                )
              : localizeTerm(
                  this,
                  "merchelloOutstanding_markedWithWarningsPlural",
                  "Marked %0% invoices as paid with warnings",
                  formattedSuccessCount,
                ),
          message: result.warnings.join(" "),
        },
      });
    } else {
      this.#notificationContext?.peek("positive", {
        data: {
          headline: localizeTerm(this, "merchelloOutstanding_paymentsRecorded", "Payments recorded"),
          message:
            result.successCount === 1
              ? localizeTerm(
                  this,
                  "merchelloOutstanding_markedPaidSingular",
                  "Successfully marked %0% invoice as paid.",
                  formattedSuccessCount,
                )
              : localizeTerm(
                  this,
                  "merchelloOutstanding_markedPaidPlural",
                  "Successfully marked %0% invoices as paid.",
                  formattedSuccessCount,
                ),
        },
      });
    }

    this._selectedInvoiceIds = new Set();
    this._loadInvoices();
  }

  private _renderFilterSection(): unknown {
    const accountCustomersOnlyLabel = localizeTerm(
      this,
      "merchelloOutstanding_accountCustomersOnly",
      "Account customers only",
    );
    const allTabLabel = localizeTerm(this, "merchelloOutstanding_tabAll", "All outstanding");
    const overdueTabLabel = localizeTerm(this, "merchelloStatus_overdue", "Overdue");
    const dueThisWeekLabel = localizeTerm(this, "merchelloOutstanding_tabDueThisWeek", "Due this week");
    const dueThisMonthLabel = localizeTerm(this, "merchelloOutstanding_tabDueThisMonth", "Due this month");

    return html`
      <div class="filters">
        <div class="filters-top">
          <div class="search-box">
            <uui-input
              type="text"
              .value=${this._pendingSearchTerm}
              placeholder=${localizeTerm(
                this,
                "merchelloOutstanding_searchPlaceholder",
                "Search by invoice number, customer name, or email...",
              )}
              label=${localizeTerm(this, "merchelloOutstanding_searchLabel", "Search outstanding invoices")}
              @input=${this._handleSearchInput}
            >
              <uui-icon name="icon-search" slot="prepend"></uui-icon>
              ${this._pendingSearchTerm
                ? html`
                    <uui-button
                      slot="append"
                      compact
                      look="secondary"
                      label=${localizeTerm(this, "merchelloOutstanding_clearSearch", "Clear search")}
                      @click=${this._handleSearchClear}
                    >
                      <uui-icon name="icon-wrong"></uui-icon>
                    </uui-button>
                  `
                : nothing}
            </uui-input>
          </div>

          <div class="header-actions">
            ${this._customerId
              ? html`
                  <span class="active-filter-chip">
                    <uui-icon name="icon-user"></uui-icon>
                    <span>
                      ${this._customerFilterName
                        ? localizeTerm(
                            this,
                            "merchelloOutstanding_filteredByCustomerName",
                            "Customer: %0%",
                            this._customerFilterName,
                          )
                        : localizeTerm(this, "merchelloOutstanding_filteredByCustomer", "Filtered by customer")}
                    </span>
                    <uui-button
                      compact
                      look="secondary"
                      label=${localizeTerm(this, "merchelloOutstanding_clearCustomerFilter", "Clear customer filter")}
                      @click=${this._handleClearCustomerFilter}
                    >
                      <uui-icon name="icon-wrong"></uui-icon>
                    </uui-button>
                  </span>
                `
              : nothing}
            <uui-toggle
              label=${accountCustomersOnlyLabel}
              .checked=${this._accountCustomersOnly}
              @change=${this._handleAccountToggle}
            >
              ${accountCustomersOnlyLabel}
            </uui-toggle>
          </div>
        </div>

        <uui-tab-group class="tabs">
          <uui-tab
            label=${allTabLabel}
            ?active=${this._activeTab === "all"}
            @click=${() => this._handleTabClick("all")}
          >
            ${allTabLabel}
          </uui-tab>
          <uui-tab
            label=${overdueTabLabel}
            ?active=${this._activeTab === "overdue"}
            @click=${() => this._handleTabClick("overdue")}
          >
            ${overdueTabLabel}
          </uui-tab>
          <uui-tab
            label=${dueThisWeekLabel}
            ?active=${this._activeTab === "dueThisWeek"}
            @click=${() => this._handleTabClick("dueThisWeek")}
          >
            ${dueThisWeekLabel}
          </uui-tab>
          <uui-tab
            label=${dueThisMonthLabel}
            ?active=${this._activeTab === "dueThisMonth"}
            @click=${() => this._handleTabClick("dueThisMonth")}
          >
            ${dueThisMonthLabel}
          </uui-tab>
        </uui-tab-group>
      </div>
    `;
  }

  private _renderSelectionBar(): unknown {
    if (!this.#permissions.has(MERCHELLO_PERMISSIONS.ordersWrite)) return nothing;
    if (this._isLoading || this._errorMessage || this._selectedInvoiceIds.size === 0) return nothing;
    const totalInfo = this._getSelectedTotalInfo();
    const formattedTotal = formatCurrency(totalInfo.amount, totalInfo.currencyCode);

    return html`
      <div class="selection-bar">
        <div class="selection-meta">
          <span class="selection-count">
            ${localizeTerm(
              this,
              "merchelloCommon_itemsSelected",
              "%0% selected",
              formatNumber(this._selectedInvoiceIds.size),
            )}
          </span>
          ${totalInfo.hasUnconvertedMultiCurrency
            ? html`
                <span class="selection-warning" role="status">
                  <uui-icon name="icon-alert"></uui-icon>
                  ${localizeTerm(
                    this,
                    "merchelloOutstanding_unconvertedMixedCurrenciesWarning",
                    "Mixed currencies selected — combined total unavailable because some invoices lack store-currency conversion.",
                  )}
                </span>
              `
            : html`
                <span class="selection-total">
                  ${totalInfo.isApproximate
                    ? localizeTerm(
                        this,
                        "merchelloOutstanding_estimatedTotal",
                        "≈ %0% (%1% est. total)",
                        formattedTotal,
                        totalInfo.currencyCode,
                      )
                    : localizeTerm(this, "merchelloOutstanding_selectedTotal", "%0% total", formattedTotal)}
                </span>
              `}
        </div>
        <uui-button
          look="primary"
          color="positive"
          label=${localizeTerm(this, "merchelloOutstanding_markSelectedAsPaidLabel", "Mark selected invoices as paid")}
          ?disabled=${this.#dialog.isOpen}
          @click=${this._handleMarkAsPaid}
        >
          ${localizeTerm(this, "merchelloOutstanding_markAsPaid", "Mark as paid")}
        </uui-button>
      </div>
    `;
  }

  private _renderErrorState(): unknown {
    return html`
      <div class="error-state" role="alert">
        <uui-icon name="icon-alert"></uui-icon>
        <span>${this._errorMessage}</span>
        <uui-button
          look="secondary"
          label=${localizeTerm(this, "merchelloOutstanding_retryLoadingLabel", "Retry loading outstanding invoices")}
          @click=${this._handleRetry}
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
          headline=${localizeTerm(this, "merchelloOutstanding_noMatchingInvoices", "No invoices match these filters")}
          message=${localizeTerm(
            this,
            "merchelloOutstanding_noMatchingInvoicesMessage",
            "Try changing search or filters to find outstanding invoices.",
          )}
        >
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
        icon="icon-check"
        headline=${localizeTerm(this, "merchelloOutstanding_noOutstandingInvoices", "No outstanding invoices")}
        message=${localizeTerm(this, "merchelloOutstanding_allInvoicesPaid", "All invoices are currently paid.")}
      ></merchello-empty-state>
    `;
  }

  private _formatDueCountdown(daysUntilDue: number | null | undefined): string | null {
    if (daysUntilDue == null) return null;
    if (daysUntilDue < 0) {
      const overdueDays = Math.abs(daysUntilDue);
      return overdueDays === 1
        ? localizeTerm(this, "merchelloOutstanding_dayOverdue", "%0% day overdue", formatNumber(overdueDays))
        : localizeTerm(this, "merchelloOutstanding_daysOverdue", "%0% days overdue", formatNumber(overdueDays));
    }
    if (daysUntilDue === 0) {
      return localizeTerm(this, "merchelloOutstanding_dueToday", "Due today");
    }
    return daysUntilDue === 1
      ? localizeTerm(this, "merchelloOutstanding_dueInDay", "Due in %0% day", formatNumber(daysUntilDue))
      : localizeTerm(this, "merchelloOutstanding_dueInDays", "Due in %0% days", formatNumber(daysUntilDue));
  }

  private _renderStatus(invoice: OrderListItemDto): unknown {
    const paymentBadge = invoice.paymentStatusDisplay
      ? html`<span class="badge ${invoice.paymentStatusCssClass || "default"}">${localizeStatusLabel(this, invoice.paymentStatusDisplay, invoice.paymentStatusCssClass)}</span>`
      : nothing;

    if (invoice.isOverdue) {
      return html`
        <div class="status-badges">
          ${paymentBadge}
          <span class="badge badge-danger">${localizeTerm(this, "merchelloStatus_overdue", "Overdue")}</span>
        </div>
      `;
    }

    if (invoice.daysUntilDue != null && invoice.daysUntilDue >= 0 && invoice.daysUntilDue <= 7) {
      return html`
        <div class="status-badges">
          ${paymentBadge}
          <span class="badge badge-warning">${localizeTerm(this, "merchelloOutstanding_dueSoon", "Due soon")}</span>
        </div>
      `;
    }

    return html`
      <div class="status-badges">
        ${paymentBadge !== nothing
          ? paymentBadge
          : html`<span class="badge badge-default">${localizeTerm(this, "merchelloStatus_unpaid", "Unpaid")}</span>`}
      </div>
    `;
  }

  private _renderSortableHeader(column: OutstandingSortBy, label: string, numeric = false): unknown {
    const isActive = this._sortBy === column;
    const ariaSort = isActive ? (this._sortDirection === "asc" ? "ascending" : "descending") : "none";

    return html`
      <uui-table-head-cell class=${numeric ? "numeric-col" : ""} aria-sort=${ariaSort}>
        <button
          type="button"
          class="sort-header-btn ${isActive ? "active" : ""}"
          aria-label=${localizeTerm(this, "merchelloOutstanding_sortBy", "Sort by %0%", label)}
          @click=${() => this._handleSortClick(column)}
        >
          <span>${label}</span>
          <uui-icon
            class="sort-icon ${isActive ? this._sortDirection : "inactive"}"
            name="icon-arrow-down"
          ></uui-icon>
        </button>
      </uui-table-head-cell>
    `;
  }

  private _renderRow(invoice: OrderListItemDto, canSelect: boolean): unknown {
    const isSelected = canSelect && this._selectedInvoiceIds.has(invoice.id);
    const amount = invoice.balanceDue ?? invoice.total;
    const dueCountdown = this._formatDueCountdown(invoice.daysUntilDue);

    return html`
      <uui-table-row
        class="clickable ${isSelected ? "selected" : ""} ${invoice.isOverdue ? "overdue" : ""}"
        tabindex="0"
        @click=${(e: Event) => this._handleRowClick(e, invoice)}
        @keydown=${(e: KeyboardEvent) => this._handleRowKeyDown(e, invoice)}
      >
        ${canSelect
          ? html`
              <uui-table-cell class="checkbox-col" @click=${(e: Event) => e.stopPropagation()}>
                <uui-checkbox
                  aria-label=${localizeTerm(
                    this,
                    "merchelloOutstanding_selectInvoiceLabel",
                    "Select invoice %0%",
                    invoice.invoiceNumber || invoice.id,
                  )}
                  ?checked=${isSelected}
                  @change=${(e: Event) => this._handleSelectInvoice(invoice.id, e)}
                ></uui-checkbox>
              </uui-table-cell>
            `
          : nothing}
        <uui-table-cell>
          <a class="invoice-link" href=${getOrderDetailHref(invoice.id)}>
            ${invoice.invoiceNumber || invoice.id}
          </a>
        </uui-table-cell>
        <uui-table-cell>
          ${invoice.customerName || localizeTerm(this, "merchelloOutstanding_unknownCustomer", "Unknown customer")}
        </uui-table-cell>
        <uui-table-cell class="amount-cell numeric-col">
          <div class="amount-primary">
            ${formatCurrency(amount, invoice.currencyCode || this._currencyCode, invoice.currencySymbol)}
            ${invoice.isMultiCurrency
              ? html`<span class="currency-badge">${invoice.currencyCode}</span>`
              : nothing}
          </div>
          ${invoice.isMultiCurrency && invoice.balanceDueInStoreCurrency != null
            ? html`<div class="amount-store-equivalent">
                ≈ ${formatCurrency(invoice.balanceDueInStoreCurrency, invoice.storeCurrencyCode || this._currencyCode, invoice.storeCurrencySymbol)}
              </div>`
            : nothing}
        </uui-table-cell>
        <uui-table-cell>
          ${invoice.dueDate
            ? html`
                <div class="due-date-cell">
                  <span class=${invoice.isOverdue ? "due-date overdue" : "due-date"}>
                    ${formatCalendarDay(invoice.dueDate)}
                  </span>
                  ${dueCountdown
                    ? html`<span class="due-countdown ${invoice.isOverdue ? "overdue" : ""}">${dueCountdown}</span>`
                    : nothing}
                </div>
              `
            : html`<span class="no-due-date">${localizeTerm(this, "merchelloOutstanding_noDueDate", "No due date")}</span>`}
        </uui-table-cell>
        <uui-table-cell>${this._renderStatus(invoice)}</uui-table-cell>
      </uui-table-row>
    `;
  }

  private _renderTable(): unknown {
    const canSelect = this.#permissions.has(MERCHELLO_PERMISSIONS.ordersWrite);
    const allSelected =
      canSelect &&
      this._invoices.length > 0 &&
      this._invoices.every((invoice) => this._selectedInvoiceIds.has(invoice.id));
    const someSelected = canSelect && this._selectedInvoiceIds.size > 0 && !allSelected;

    return html`
      <div class="table-container">
        <uui-table class="merchello-table outstanding-table">
          <uui-table-head>
            ${canSelect
              ? html`
                  <uui-table-head-cell class="checkbox-col" @click=${(e: Event) => e.stopPropagation()}>
                    <uui-checkbox
                      aria-label=${localizeTerm(this, "merchelloOutstanding_selectAllLabel", "Select all outstanding invoices")}
                      ?checked=${allSelected}
                      .indeterminate=${someSelected}
                      @change=${this._handleSelectAll}
                    ></uui-checkbox>
                  </uui-table-head-cell>
                `
              : nothing}
            ${this._renderSortableHeader("invoiceNumber", localizeTerm(this, "merchelloOutstanding_colInvoice", "Invoice"))}
            ${this._renderSortableHeader("customer", localizeTerm(this, "merchelloOutstanding_colCustomer", "Customer"))}
            ${this._renderSortableHeader("total", localizeTerm(this, "merchelloOutstanding_colAmountDue", "Amount due"), true)}
            ${this._renderSortableHeader("dueDate", localizeTerm(this, "merchelloOutstanding_colDueDate", "Due date"))}
            <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_status", "Status")}</uui-table-head-cell>
          </uui-table-head>
          ${this._invoices.map((invoice) => this._renderRow(invoice, canSelect))}
        </uui-table>
      </div>
    `;
  }

  private _renderContent(): unknown {
    if (this._isLoading) {
      return html`
        <div
          class="loading"
          role="status"
          aria-label=${localizeTerm(this, "merchelloOutstanding_loadingLabel", "Loading outstanding invoices")}
        >
          <uui-loader></uui-loader>
        </div>
      `;
    }

    if (this._errorMessage) {
      return this._renderErrorState();
    }

    if (this._invoices.length === 0) {
      return this._renderEmptyState();
    }

    return this._renderTable();
  }

  override render() {
    const showPagination = !this._isLoading && !this._errorMessage && this._invoices.length > 0;

    return html`
      <umb-body-layout header-fit-height main-no-padding>
        <div class="outstanding-container layout-container">
          ${this._renderFilterSection()} ${this._renderSelectionBar()} ${this._renderContent()}

          ${showPagination
            ? html`
                <merchello-pagination
                  .state=${this._getPaginationState()}
                  .disabled=${this._isLoading}
                  @page-change=${this._handlePageChange}
                ></merchello-pagination>
              `
            : nothing}
        </div>
      </umb-body-layout>
    `;
  }

  static override readonly styles = [
    collectionLayoutStyles,
    merchelloTableStyles,
    badgeStyles,
    css`
    :host {
      display: block;
      height: 100%;
      background: var(--uui-color-background);
    }

    .active-filter-chip {
      display: inline-flex;
      align-items: center;
      gap: var(--uui-size-space-2);
      padding: 2px var(--uui-size-space-2) 2px var(--uui-size-space-3);
      border: 1px solid var(--uui-color-border);
      border-radius: 999px;
      background: var(--uui-color-surface);
      font-size: 0.8125rem;
      color: var(--uui-color-text);
    }

    .selection-bar {
      display: flex;
      flex-wrap: wrap;
      align-items: center;
      justify-content: space-between;
      gap: var(--uui-size-space-3);
      padding: var(--uui-size-space-3);
      background: var(--uui-color-surface);
      border: 1px solid var(--uui-color-border);
      border-radius: var(--uui-border-radius);
    }

    .amount-primary {
      display: flex;
      align-items: center;
      justify-content: flex-end;
      gap: var(--uui-size-space-2);
    }

    .currency-badge {
      padding: 1px 6px;
      border: 1px solid var(--uui-color-border);
      border-radius: 999px;
      font-size: 0.7rem;
      font-weight: 500;
      color: var(--uui-color-text-alt);
    }

    .amount-store-equivalent {
      font-size: 0.75rem;
      font-weight: 400;
      color: var(--uui-color-text-alt);
    }

    .selection-meta {
      display: flex;
      flex-wrap: wrap;
      gap: var(--uui-size-space-3);
      align-items: center;
      font-size: 0.875rem;
    }

    .selection-count {
      font-weight: 600;
      color: var(--uui-color-text);
      font-variant-numeric: tabular-nums;
    }

    .selection-total {
      color: var(--uui-color-text-alt);
      font-variant-numeric: tabular-nums;
    }

    .selection-warning {
      display: inline-flex;
      align-items: center;
      gap: var(--uui-size-space-1);
      padding: 2px var(--uui-size-space-2);
      border-radius: var(--uui-border-radius);
      background: var(--merchello-color-warning-status-background, #8a6500);
      color: #fff;
      font-size: 0.8125rem;
      font-weight: 500;
    }

    .loading {
      display: flex;
      justify-content: center;
      padding: var(--uui-size-space-6);
    }

    .error-state {
      display: flex;
      gap: var(--uui-size-space-3);
      align-items: center;
      padding: var(--uui-size-space-3);
      border-radius: var(--uui-border-radius);
      background: var(--uui-color-danger-standalone);
      color: var(--uui-color-danger-contrast);
    }

    .error-state span {
      flex: 1;
    }

    .outstanding-table {
      width: 100%;
    }

    uui-table-head-cell,
    uui-table-cell {
      white-space: nowrap;
    }

    .checkbox-col {
      width: 40px;
    }

    .sort-header-btn {
      display: inline-flex;
      align-items: center;
      gap: var(--uui-size-space-1);
      border: 0;
      background: transparent;
      padding: 0;
      font: inherit;
      font-weight: inherit;
      color: inherit;
      cursor: pointer;
    }

    .numeric-col .sort-header-btn {
      width: 100%;
      justify-content: flex-end;
    }

    .sort-header-btn:hover,
    .sort-header-btn.active {
      color: var(--uui-color-interactive);
    }

    .sort-header-btn:focus-visible {
      outline: 2px solid var(--uui-color-interactive);
      outline-offset: 2px;
      border-radius: 2px;
    }

    .sort-icon {
      font-size: 0.75rem;
      transition: transform 0.15s ease, opacity 0.15s ease;
    }

    .sort-icon.inactive {
      opacity: 0.3;
    }

    .sort-header-btn:hover .sort-icon.inactive {
      opacity: 0.7;
    }

    .sort-icon.asc {
      transform: rotate(180deg);
    }

    uui-table-row.clickable {
      cursor: pointer;
    }

    uui-table-row.clickable:hover {
      background: var(--uui-color-surface-emphasis);
    }

    uui-table-row.clickable:focus-visible {
      outline: 2px solid var(--uui-color-interactive);
      outline-offset: -2px;
    }

    uui-table-row.selected {
      background: color-mix(in srgb, var(--uui-color-selected) 10%, transparent);
    }

    uui-table-row.overdue {
      background: color-mix(in srgb, var(--uui-color-danger) 5%, transparent);
    }

    uui-table-row.overdue:hover {
      background: color-mix(in srgb, var(--uui-color-danger) 10%, transparent);
    }

    .invoice-link {
      color: var(--uui-color-interactive);
      text-decoration: none;
      font-weight: 600;
    }

    .invoice-link:hover {
      text-decoration: underline;
    }

    .amount-cell {
      font-weight: 600;
    }

    .due-date-cell {
      display: flex;
      flex-direction: column;
      gap: 2px;
    }

    .due-date {
      font-size: 0.875rem;
    }

    .due-date.overdue {
      color: var(--uui-color-danger);
      font-weight: 600;
    }

    .due-countdown {
      font-size: 0.75rem;
      color: var(--uui-color-text-alt);
    }

    .due-countdown.overdue {
      color: var(--uui-color-danger);
    }

    .no-due-date {
      color: var(--uui-color-text-alt);
    }

    .status-badges {
      display: inline-flex;
      align-items: center;
      gap: var(--uui-size-space-1);
    }
  `,
  ];
}

export default MerchelloOutstandingListElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-outstanding-list": MerchelloOutstandingListElement;
  }
}
