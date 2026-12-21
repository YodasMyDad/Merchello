import { LitElement, html, css, nothing, live } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { UMB_MODAL_MANAGER_CONTEXT } from "@umbraco-cms/backoffice/modal";
import type { UmbModalManagerContext } from "@umbraco-cms/backoffice/modal";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import type {
  CustomerFilterOptionsDto,
  CustomerListItemDto,
  CustomerListParams,
  CustomerSortBy,
  CustomerSortDir,
  ExportCustomersRequestDto,
} from "@customers/types/customer.types.js";
import type { PaginationState, PageChangeEventDetail } from "@shared/types/pagination.types.js";
import { MerchelloApi } from "@api/merchello-api.js";
import { getCurrencyCode, getStoreSettings } from "@api/store-settings.js";
import { formatCurrency, formatNumber, formatShortDate } from "@shared/utils/formatting.js";
import { triggerBlobDownload } from "@shared/utils/file-download.js";
import { getCustomerDetailHref, navigateToCustomerDetail } from "@shared/utils/navigation.js";
import { MERCHELLO_ACCOUNT_ACTIVATION_MODAL } from "@customers/modals/account-activation-modal.token.js";
import { MERCHELLO_CUSTOMER_CREATE_MODAL } from "@customers/modals/customer-create-modal.token.js";
import { MERCHELLO_CUSTOMER_MERGE_MODAL } from "@customers/modals/customer-merge-modal.token.js";
import { MERCHELLO_CUSTOMER_ORDERS_MODAL } from "@orders/modals/customer-orders-modal.token.js";
import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import { MerchelloPermissionsController } from "@permissions/controllers/permissions.controller.js";
import "@shared/components/pagination.element.js";
import "@shared/components/merchello-empty-state.element.js";
import "@shared/components/tag-input.element.js";
import "@extensions/components/merchello-extension-slots.element.js";
import { collectionLayoutStyles } from "@shared/styles/collection-layout.styles.js";
import { merchelloTableStyles } from "@shared/styles/table.styles.js";
import { getActiveStoreId, MERCHELLO_STORE_CHANGED_EVENT } from "@stores/services/active-store.store.js";
import { localizeTerm } from "@localization/utils/localize.js";
import { getMarketingStatusMeta } from "@customers/utils/marketing-consent.utils.js";

type BooleanFilterValue = "" | "true" | "false";
type ActiveBulkPanel = "none" | "tags" | "segments";

const MAX_BULK_SELECTION = 200;

@customElement("merchello-customers-list")
export class MerchelloCustomersListElement extends UmbElementMixin(LitElement) {
  @state() private _customers: CustomerListItemDto[] = [];
  @state() private _filterOptions: CustomerFilterOptionsDto | null = null;
  @state() private _isLoading = true;
  @state() private _errorMessage: string | null = null;
  @state() private _page = 1;
  @state() private _pageSize = 50;
  @state() private _totalItems = 0;
  @state() private _totalPages = 0;

  @state() private _searchTerm = "";
  @state() private _pendingSearchTerm = "";
  @state() private _showFilters = false;
  @state() private _includeAnonymized = false;
  @state() private _marketingStatus = "";
  @state() private _tagFilter = "";
  @state() private _segmentIdFilter = "";
  @state() private _countryCodeFilter = "";
  @state() private _flaggedFilter: BooleanFilterValue = "";
  @state() private _taxExemptFilter: BooleanFilterValue = "";
  @state() private _accountTermsFilter: BooleanFilterValue = "";
  @state() private _memberAccountFilter: BooleanFilterValue = "";
  @state() private _sortBy: CustomerSortBy = "dateCreated";
  @state() private _sortDir: CustomerSortDir = "desc";

  @state() private _selectedCustomers: Set<string> = new Set();

  @state() private _activeBulkPanel: ActiveBulkPanel = "none";
  @state() private _bulkAddTags: string[] = [];
  @state() private _bulkRemoveTags: string[] = [];
  @state() private _bulkSegmentId = "";
  @state() private _isRunningBulkAction = false;
  @state() private _isExporting = false;

  private _searchDebounceTimer: ReturnType<typeof setTimeout> | null = null;
  #modalManager?: UmbModalManagerContext;
  #notificationContext?: UmbNotificationContext;
  #permissions = new MerchelloPermissionsController(this);
  #isConnected = false;
  #loadRequestId = 0;
  #filterOptionsRequestId = 0;

  private get _canWriteCustomers(): boolean {
    return this.#permissions.has(MERCHELLO_PERMISSIONS.customersWrite);
  }

  private get _canReadOrders(): boolean {
    return this.#permissions.has(MERCHELLO_PERMISSIONS.ordersRead);
  }

  private get _canExportCustomers(): boolean {
    return this.#permissions.has(MERCHELLO_PERMISSIONS.customersExport);
  }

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
    this._selectedCustomers = new Set();
    this._activeBulkPanel = "none";
    this._page = 1;
    void this._initializeAndLoad();
  };

  override connectedCallback(): void {
    super.connectedCallback();
    this.#isConnected = true;
    window.addEventListener(MERCHELLO_STORE_CHANGED_EVENT, this.#handleStoreChanged);
    void this._initializeAndLoad();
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

  private async _initializeAndLoad(): Promise<void> {
    const settings = await getStoreSettings();
    if (!this.#isConnected) return;

    this._pageSize = settings.defaultPaginationPageSize;
    void this._loadFilterOptions();
    await this._loadCustomers();
  }

  private async _loadFilterOptions(): Promise<void> {
    const requestId = ++this.#filterOptionsRequestId;
    const { data } = await MerchelloApi.getCustomerFilterOptions();
    if (!this.#isConnected || requestId !== this.#filterOptionsRequestId) return;
    if (data) {
      this._filterOptions = data;
      const manualSegments = data.segments.filter((s) => s.segmentType === "Manual");
      if (!this._bulkSegmentId && manualSegments.length > 0) {
        this._bulkSegmentId = manualSegments[0].id;
      }
    }
  }

  private _parseBooleanFilter(value: BooleanFilterValue): boolean | undefined {
    if (value === "true") return true;
    if (value === "false") return false;
    return undefined;
  }

  private _buildQueryParams(): CustomerListParams {
    const params: CustomerListParams = {
      page: this._page,
      pageSize: this._pageSize,
      includeAnonymized: this._includeAnonymized,
      sortBy: this._sortBy,
      sortDir: this._sortDir,
    };

    if (this._searchTerm.trim()) {
      params.search = this._searchTerm.trim();
    }
    if (this._marketingStatus) {
      params.marketingStatus = this._marketingStatus;
    }
    if (this._tagFilter) {
      params.tag = this._tagFilter;
    }
    if (this._segmentIdFilter) {
      params.segmentId = this._segmentIdFilter;
    }
    if (this._countryCodeFilter) {
      params.countryCode = this._countryCodeFilter;
    }

    const isFlagged = this._parseBooleanFilter(this._flaggedFilter);
    if (isFlagged !== undefined) {
      params.isFlagged = isFlagged;
    }

    const taxExempt = this._parseBooleanFilter(this._taxExemptFilter);
    if (taxExempt !== undefined) {
      params.taxExempt = taxExempt;
    }

    const hasAccountTerms = this._parseBooleanFilter(this._accountTermsFilter);
    if (hasAccountTerms !== undefined) {
      params.hasAccountTerms = hasAccountTerms;
    }

    const hasMemberAccount = this._parseBooleanFilter(this._memberAccountFilter);
    if (hasMemberAccount !== undefined) {
      params.hasMemberAccount = hasMemberAccount;
    }

    return params;
  }

  private async _loadCustomers(): Promise<void> {
    const requestId = ++this.#loadRequestId;
    this._isLoading = true;
    this._errorMessage = null;

    const { data, error } = await MerchelloApi.getCustomers(this._buildQueryParams());

    if (!this.#isConnected || requestId !== this.#loadRequestId) return;

    if (error) {
      this._errorMessage = error.message;
      this._isLoading = false;
      return;
    }

    if (data) {
      this._customers = data.items;
      this._totalItems = data.totalItems;
      this._totalPages = data.totalPages;
    }

    this._isLoading = false;
  }

  private _getActiveFilterCount(): number {
    let count = 0;
    if (this._marketingStatus) count++;
    if (this._tagFilter) count++;
    if (this._segmentIdFilter) count++;
    if (this._countryCodeFilter) count++;
    if (this._flaggedFilter) count++;
    if (this._taxExemptFilter) count++;
    if (this._accountTermsFilter) count++;
    if (this._memberAccountFilter) count++;
    if (this._includeAnonymized) count++;
    return count;
  }

  private _hasAnyActiveCriteria(): boolean {
    return Boolean(this._searchTerm.trim()) || this._getActiveFilterCount() > 0;
  }

  private _applyFilterChange(mutator: () => void): void {
    mutator();
    this._page = 1;
    this._selectedCustomers = new Set();
    void this._loadCustomers();
  }

  private _handleClearAllFilters(): void {
    this._marketingStatus = "";
    this._tagFilter = "";
    this._segmentIdFilter = "";
    this._countryCodeFilter = "";
    this._flaggedFilter = "";
    this._taxExemptFilter = "";
    this._accountTermsFilter = "";
    this._memberAccountFilter = "";
    this._includeAnonymized = false;
    this._page = 1;
    this._selectedCustomers = new Set();
    void this._loadCustomers();
  }

  private _handleSort(column: CustomerSortBy): void {
    if (this._sortBy === column) {
      this._sortDir = this._sortDir === "asc" ? "desc" : "asc";
    } else {
      this._sortBy = column;
      this._sortDir = column === "name" || column === "email" ? "asc" : "desc";
    }
    this._page = 1;
    void this._loadCustomers();
  }

  private _getAriaSort(column: CustomerSortBy): "ascending" | "descending" | "none" {
    if (this._sortBy !== column) return "none";
    return this._sortDir === "asc" ? "ascending" : "descending";
  }

  private _handleSearchInput(e: Event): void {
    const input = e.target as HTMLInputElement;
    const value = input.value;
    this._pendingSearchTerm = value;

    if (this._searchDebounceTimer) {
      clearTimeout(this._searchDebounceTimer);
    }

    this._searchDebounceTimer = setTimeout(() => {
      this._searchTerm = value;
      this._page = 1;
      this._selectedCustomers = new Set();
      this._activeBulkPanel = "none";
      void this._loadCustomers();
    }, 300);
  }

  private _handleSearchClear(): void {
    if (this._searchDebounceTimer) {
      clearTimeout(this._searchDebounceTimer);
      this._searchDebounceTimer = null;
    }
    this._pendingSearchTerm = "";
    this._searchTerm = "";
    this._page = 1;
    this._selectedCustomers = new Set();
    this._activeBulkPanel = "none";
    void this._loadCustomers();
  }

  private _isAnchorClick(event: Event): boolean {
    const interactiveTags = new Set(["A", "BUTTON", "UUI-BUTTON", "INPUT", "UUI-CHECKBOX", "SELECT", "UUI-SELECT"]);
    return event
      .composedPath()
      .some((node) => node instanceof HTMLElement && interactiveTags.has(node.tagName));
  }

  private _handleRowClick(event: Event, customer: CustomerListItemDto): void {
    if (this._isAnchorClick(event)) return;
    navigateToCustomerDetail(customer.id);
  }

  private _handleRowKeydown(event: KeyboardEvent, customer: CustomerListItemDto): void {
    if (event.key !== "Enter" && event.key !== " ") return;
    if (this._isAnchorClick(event)) return;
    event.preventDefault();
    navigateToCustomerDetail(customer.id);
  }

  private async _handleCopyEmail(event: Event, email: string): Promise<void> {
    event.stopPropagation();
    if (!email || !navigator.clipboard?.writeText) return;
    try {
      await navigator.clipboard.writeText(email);
      this.#notificationContext?.peek("positive", {
        data: {
          headline: localizeTerm(this, "merchelloCommon_copied", "Copied"),
          message: localizeTerm(this, "merchelloCustomers_copiedEmailMessage", "Copied %0% to clipboard.", email),
        },
      });
    } catch {
      this.#notificationContext?.peek("warning", {
        data: {
          headline: localizeTerm(this, "merchelloCustomers_copyFailedHeadline", "Copy failed"),
          message: localizeTerm(this, "merchelloCustomers_copyEmailFailedMessage", "Unable to copy email address."),
        },
      });
    }
  }

  private _handlePageChange(e: CustomEvent<PageChangeEventDetail>): void {
    this._page = e.detail.page;
    void this._loadCustomers();
  }

  private _getPaginationState(): PaginationState {
    return {
      page: this._page,
      pageSize: this._pageSize,
      totalItems: this._totalItems,
      totalPages: this._totalPages,
    };
  }

  private _handleViewOrders(customer: CustomerListItemDto): void {
    if (!customer.email) return;

    const customerName = [customer.firstName, customer.lastName]
      .filter(Boolean)
      .join(" ") || customer.email;

    this.#modalManager?.open(this, MERCHELLO_CUSTOMER_ORDERS_MODAL, {
      data: {
        email: customer.email,
        customerName,
        customerId: customer.id,
        hasAccountTerms: customer.hasAccountTerms,
      },
    });
  }

  private async _handleCreateCustomer(): Promise<void> {
    const modal = this.#modalManager?.open(this, MERCHELLO_CUSTOMER_CREATE_MODAL, {
      data: {},
    });

    const result = await modal?.onSubmit().catch(() => undefined);
    if (!this.#isConnected) return;

    if (result?.isCreated) {
      this.#notificationContext?.peek("positive", {
        data: {
          headline: localizeTerm(this, "merchelloCustomers_customerCreatedHeadline", "Customer created"),
          message: localizeTerm(this, "merchelloCustomers_customerCreatedMessage", "The customer record has been created."),
        },
      });
      void this._loadFilterOptions();
      void this._loadCustomers();
    }
  }

  private async _handleOpenAccountActivationModal(mode: "bulk" | "selected"): Promise<void> {
    if (!this._canWriteCustomers || !this.#modalManager) return;

    const customerIds = mode === "selected" ? Array.from(this._selectedCustomers) : undefined;
    if (mode === "selected" && (!customerIds || customerIds.length === 0)) {
      return;
    }

    const modal = this.#modalManager.open(this, MERCHELLO_ACCOUNT_ACTIVATION_MODAL, {
      data: {
        mode,
        customerIds,
        segments: this._filterOptions?.segments,
      },
    });

    const result = await modal?.onSubmit().catch(() => undefined);
    if (!this.#isConnected) return;

    if (result && result.sentCount > 0) {
      if (mode === "selected") {
        this._selectedCustomers = new Set();
        this._activeBulkPanel = "none";
      }
      void this._loadCustomers();
    }
  }

  private async _handleMergeCustomers(): Promise<void> {
    const modal = this.#modalManager?.open(this, MERCHELLO_CUSTOMER_MERGE_MODAL, {
      data: {},
    });

    const result = await modal?.onSubmit().catch(() => undefined);
    if (!this.#isConnected) return;

    if (result?.isMerged) {
      this.#notificationContext?.peek("positive", {
        data: {
          headline: localizeTerm(this, "merchelloCustomers_customersMergedHeadline", "Customers merged"),
          message: localizeTerm(
            this,
            "merchelloCustomers_customersMergedDetailMessage",
            "Customer records have been merged into the surviving profile.",
          ),
        },
      });
      this._selectedCustomers = new Set();
      void this._loadFilterOptions();
      void this._loadCustomers();
    }
  }

  private async _handleBulkApplyTags(): Promise<void> {
    const customerIds = Array.from(this._selectedCustomers);
    if (customerIds.length === 0 || this._isRunningBulkAction) return;

    const addInput = this.shadowRoot?.querySelector<HTMLElement & { commitPendingInput?: () => string[] }>(
      "merchello-tag-input[data-bulk-tags='add']",
    );
    const removeInput = this.shadowRoot?.querySelector<HTMLElement & { commitPendingInput?: () => string[] }>(
      "merchello-tag-input[data-bulk-tags='remove']",
    );
    const addTags = addInput?.commitPendingInput ? addInput.commitPendingInput() : this._bulkAddTags;
    const removeTags = removeInput?.commitPendingInput ? removeInput.commitPendingInput() : this._bulkRemoveTags;
    this._bulkAddTags = addTags;
    this._bulkRemoveTags = removeTags;

    if (addTags.length === 0 && removeTags.length === 0) {
      this.#notificationContext?.peek("warning", {
        data: {
          headline: localizeTerm(this, "merchelloCustomers_bulkTagsEmptyHeadline", "No tags specified"),
          message: localizeTerm(this, "merchelloCustomers_bulkTagsEmptyMessage", "Enter at least one tag to add or remove."),
        },
      });
      return;
    }

    this._isRunningBulkAction = true;
    const { data, error } = await MerchelloApi.bulkUpdateCustomerTags({
      customerIds,
      addTags,
      removeTags,
    });
    if (!this.#isConnected) return;
    this._isRunningBulkAction = false;

    if (error || !data) {
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(this, "merchelloCustomers_bulkActionFailedHeadline", "Bulk action failed"),
          message: error?.message ?? localizeTerm(this, "merchelloCustomers_bulkTagsFailedMessage", "Unable to update tags."),
        },
      });
      return;
    }

    const hasFailures = data.failedCount > 0;
    this.#notificationContext?.peek(hasFailures ? "warning" : "positive", {
      data: {
        headline: localizeTerm(this, "merchelloCustomers_bulkTagsAppliedHeadline", "Tags updated"),
        message: hasFailures
          ? localizeTerm(
              this,
              "merchelloCustomers_bulkActionPartialSummary",
              "Updated %0% customers (%1% skipped, %2% failed). %3%",
              data.succeededCount,
              data.skippedCount,
              data.failedCount,
              data.errors?.[0] ?? "",
            ).trim()
          : localizeTerm(
              this,
              "merchelloCustomers_bulkActionSummary",
              "Updated %0% customers (%1% skipped).",
              data.succeededCount,
              data.skippedCount,
            ),
      },
    });

    this._bulkAddTags = [];
    this._bulkRemoveTags = [];
    this._activeBulkPanel = "none";
    this._selectedCustomers = new Set();
    void this._loadFilterOptions();
    void this._loadCustomers();
  }

  private async _handleBulkUpdateSegment(action: "add" | "remove"): Promise<void> {
    const customerIds = Array.from(this._selectedCustomers);
    if (customerIds.length === 0 || !this._bulkSegmentId || this._isRunningBulkAction) return;

    this._isRunningBulkAction = true;
    const { data, error } = await MerchelloApi.bulkUpdateCustomerSegments({
      customerIds,
      segmentId: this._bulkSegmentId,
      action,
    });
    if (!this.#isConnected) return;
    this._isRunningBulkAction = false;

    if (error || !data) {
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(this, "merchelloCustomers_bulkActionFailedHeadline", "Bulk action failed"),
          message: error?.message ?? localizeTerm(this, "merchelloCustomers_bulkSegmentFailedMessage", "Unable to update segment membership."),
        },
      });
      return;
    }

    const hasFailures = data.failedCount > 0;
    this.#notificationContext?.peek(hasFailures ? "warning" : "positive", {
      data: {
        headline: action === "add"
          ? localizeTerm(this, "merchelloCustomers_bulkSegmentAddedHeadline", "Added to segment")
          : localizeTerm(this, "merchelloCustomers_bulkSegmentRemovedHeadline", "Removed from segment"),
        message: hasFailures
          ? localizeTerm(
              this,
              "merchelloCustomers_bulkActionPartialSummary",
              "Updated %0% customers (%1% skipped, %2% failed). %3%",
              data.succeededCount,
              data.skippedCount,
              data.failedCount,
              data.errors?.[0] ?? "",
            ).trim()
          : localizeTerm(
              this,
              "merchelloCustomers_bulkActionSummary",
              "Updated %0% customers (%1% skipped).",
              data.succeededCount,
              data.skippedCount,
            ),
      },
    });

    this._activeBulkPanel = "none";
    this._selectedCustomers = new Set();
    void this._loadCustomers();
  }

  private async _handleExportCsv(selectedOnly: boolean): Promise<void> {
    if (!this._canExportCustomers || this._isExporting) return;

    this._isExporting = true;
    const query = this._buildQueryParams();
    const request: ExportCustomersRequestDto = selectedOnly
      ? {
          customerIds: Array.from(this._selectedCustomers),
          includeAnonymized: this._includeAnonymized,
        }
      : {
          search: query.search,
          includeAnonymized: query.includeAnonymized,
          marketingStatus: query.marketingStatus,
          tag: query.tag,
          isFlagged: query.isFlagged,
          taxExempt: query.taxExempt,
          hasAccountTerms: query.hasAccountTerms,
          hasMemberAccount: query.hasMemberAccount,
          countryCode: query.countryCode,
          segmentId: query.segmentId,
          sortBy: query.sortBy,
          sortDir: query.sortDir,
        };

    const { blob, filename, error } = await MerchelloApi.exportCustomersCsv(request);
    if (!this.#isConnected) return;
    this._isExporting = false;

    if (error || !blob) {
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(this, "merchelloCustomers_exportFailedHeadline", "Export failed"),
          message: error?.message ?? localizeTerm(this, "merchelloCustomers_exportCsvFailedMessage", "Unable to export customers CSV."),
        },
      });
      return;
    }

    triggerBlobDownload(blob, filename ?? "merchello-customers.csv");
  }

  private _getCustomerName(customer: CustomerListItemDto): string {
    const name = [customer.firstName, customer.lastName].filter(Boolean).join(" ");
    return name || customer.email || localizeTerm(this, "merchelloCustomers_notAvailable", "N/A");
  }

  private _formatLocation(customer: CustomerListItemDto): string {
    const parts = [customer.townCity, customer.countryCode || customer.country].filter(
      (part): part is string => Boolean(part && part.trim()),
    );
    return parts.length > 0 ? parts.join(", ") : "—";
  }

  private _renderLoadingState(): unknown {
    return html`<div class="loading" role="status"><uui-loader></uui-loader></div>`;
  }

  private _renderErrorState(): unknown {
    return html`
      <div class="error-banner" role="alert">
        <uui-icon name="icon-alert"></uui-icon>
        <span>${this._errorMessage}</span>
        <uui-button
          look="secondary"
          label=${localizeTerm(this, "merchelloCustomers_retryLoadingCustomers", "Retry loading customers")}
          @click=${() => void this._loadCustomers()}>
          ${localizeTerm(this, "merchelloCommon_retry", "Retry")}
        </uui-button>
      </div>
    `;
  }

  private _renderEmptyState(): unknown {
    if (this._hasAnyActiveCriteria()) {
      return html`
        <merchello-empty-state
          icon="icon-search"
          headline=${localizeTerm(this, "merchelloCustomers_noCustomersFound", "No customers found")}
          message=${localizeTerm(this, "merchelloCustomers_tryAdjustingFilters", "Try adjusting your search or filter criteria.")}>
          <uui-button
            slot="action"
            look="secondary"
            label=${localizeTerm(this, "merchelloCommon_clearFilters", "Clear filters")}
            @click=${() => {
              this._pendingSearchTerm = "";
              this._searchTerm = "";
              this._handleClearAllFilters();
            }}>
            ${localizeTerm(this, "merchelloCommon_clearFilters", "Clear filters")}
          </uui-button>
        </merchello-empty-state>
      `;
    }

    return html`
      <merchello-empty-state
        icon="icon-users"
        headline=${localizeTerm(this, "merchelloCustomers_noCustomersYet", "No customers yet")}
        message=${localizeTerm(
          this,
          "merchelloCustomers_noCustomersYetDescription",
          "Customers are created automatically when orders are placed.",
        )}>
        ${this._canWriteCustomers
          ? html`
              <uui-button
                slot="action"
                look="primary"
                color="positive"
                label=${localizeTerm(this, "merchelloCustomers_addCustomer", "Add customer")}
                @click=${this._handleCreateCustomer}>
                <uui-icon name="icon-add"></uui-icon>
                ${localizeTerm(this, "merchelloCustomers_addCustomer", "Add customer")}
              </uui-button>
            `
          : nothing}
      </merchello-empty-state>
    `;
  }

  private _renderActiveFilterChips(): unknown {
    const chips: Array<{ label: string; onClear: () => void }> = [];
    const marketingLabels: Record<string, string> = {
      confirmed: localizeTerm(this, "merchelloCustomers_marketingOptInConfirmed", "Confirmed opt-in"),
      single: localizeTerm(this, "merchelloCustomers_marketingOptInSingle", "Single opt-in"),
      pending: localizeTerm(this, "merchelloCustomers_marketingOptInPending", "Pending confirmation"),
      unsubscribed: localizeTerm(this, "merchelloCustomers_marketingStatusNotSubscribed", "Not subscribed"),
    };

    if (this._marketingStatus) {
      chips.push({
        label: `${localizeTerm(this, "merchelloCustomers_marketingColumn", "Marketing")}: ${marketingLabels[this._marketingStatus] ?? this._marketingStatus}`,
        onClear: () => this._applyFilterChange(() => (this._marketingStatus = "")),
      });
    }
    if (this._tagFilter) {
      chips.push({
        label: `${localizeTerm(this, "merchelloCustomers_filterTag", "Tag")}: ${this._tagFilter}`,
        onClear: () => this._applyFilterChange(() => (this._tagFilter = "")),
      });
    }
    if (this._segmentIdFilter) {
      const segName =
        this._filterOptions?.segments.find((s) => s.id === this._segmentIdFilter)?.name ??
        localizeTerm(this, "merchelloCustomers_filterSegment", "Segment");
      chips.push({
        label: `${localizeTerm(this, "merchelloCustomers_filterSegment", "Segment")}: ${segName}`,
        onClear: () => this._applyFilterChange(() => (this._segmentIdFilter = "")),
      });
    }
    if (this._countryCodeFilter) {
      const countryLabel =
        this._filterOptions?.countries.find((c) => c.value === this._countryCodeFilter)?.label ??
        this._countryCodeFilter;
      chips.push({
        label: `${localizeTerm(this, "merchelloCommon_country", "Country")}: ${countryLabel}`,
        onClear: () => this._applyFilterChange(() => (this._countryCodeFilter = "")),
      });
    }
    if (this._flaggedFilter) {
      chips.push({
        label: `${localizeTerm(this, "merchelloCustomers_flaggedBadge", "Flagged")}: ${this._flaggedFilter === "true" ? localizeTerm(this, "merchelloCommon_yes", "Yes") : localizeTerm(this, "merchelloCommon_no", "No")}`,
        onClear: () => this._applyFilterChange(() => (this._flaggedFilter = "")),
      });
    }
    if (this._taxExemptFilter) {
      chips.push({
        label: `${localizeTerm(this, "merchelloCustomers_taxExempt", "Tax exempt")}: ${this._taxExemptFilter === "true" ? localizeTerm(this, "merchelloCommon_yes", "Yes") : localizeTerm(this, "merchelloCommon_no", "No")}`,
        onClear: () => this._applyFilterChange(() => (this._taxExemptFilter = "")),
      });
    }
    if (this._accountTermsFilter) {
      chips.push({
        label: `${localizeTerm(this, "merchelloCustomers_accountTerms", "Account terms")}: ${this._accountTermsFilter === "true" ? localizeTerm(this, "merchelloCommon_yes", "Yes") : localizeTerm(this, "merchelloCommon_no", "No")}`,
        onClear: () => this._applyFilterChange(() => (this._accountTermsFilter = "")),
      });
    }
    if (this._memberAccountFilter) {
      chips.push({
        label: `${localizeTerm(this, "merchelloCustomers_accountStatusFilter", "Member account")}: ${this._memberAccountFilter === "true" ? localizeTerm(this, "merchelloCustomers_accountStatusLinked", "Linked account") : localizeTerm(this, "merchelloCustomers_accountStatusUnlinked", "No account")}`,
        onClear: () => this._applyFilterChange(() => (this._memberAccountFilter = "")),
      });
    }
    if (this._includeAnonymized) {
      chips.push({
        label: localizeTerm(this, "merchelloCustomers_showAnonymised", "Show anonymised"),
        onClear: () => this._applyFilterChange(() => (this._includeAnonymized = false)),
      });
    }

    if (chips.length === 0) return nothing;

    return html`
      <div class="active-filters-bar" role="region" aria-label=${localizeTerm(this, "merchelloCustomers_activeFiltersRegion", "Active filters")}>
        ${chips.map(
          (chip) => html`
            <span class="active-filter-chip">
              <span>${chip.label}</span>
              <button
                type="button"
                class="chip-dismiss"
                aria-label=${localizeTerm(this, "merchelloCommon_remove", "Remove")}
                @click=${chip.onClear}>
                <uui-icon name="icon-wrong"></uui-icon>
              </button>
            </span>
          `,
        )}
        <uui-button
          compact
          look="secondary"
          label=${localizeTerm(this, "merchelloCommon_clearAll", "Clear all")}
          @click=${this._handleClearAllFilters}>
          ${localizeTerm(this, "merchelloCommon_clearAll", "Clear all")}
        </uui-button>
      </div>
    `;
  }

  private _renderFilterBar(): unknown {
    if (!this._showFilters) return nothing;
    const allOption = localizeTerm(this, "merchelloCommon_all", "All");
    const yesOption = localizeTerm(this, "merchelloCommon_yes", "Yes");
    const noOption = localizeTerm(this, "merchelloCommon_no", "No");
    const tags = this._filterOptions?.tags ?? [];
    const countries = this._filterOptions?.countries ?? [];
    const segments = this._filterOptions?.segments ?? [];

    return html`
      <div class="filter-panel" role="region" aria-label=${localizeTerm(this, "merchelloCustomers_filtersRegion", "Customer filters")}>
        <div class="filter-field">
          <label for="cl-filter-marketing">${localizeTerm(this, "merchelloCustomers_marketingColumn", "Marketing")}</label>
          <uui-select
            id="cl-filter-marketing"
            label=${localizeTerm(this, "merchelloCustomers_marketingStatusFilterLabel", "Filter by marketing status")}
            .options=${[
              { name: localizeTerm(this, "merchelloCustomers_marketingStatusAll", "All marketing statuses"), value: "", selected: this._marketingStatus === "" },
              { name: localizeTerm(this, "merchelloCustomers_marketingOptInConfirmed", "Confirmed opt-in"), value: "confirmed", selected: this._marketingStatus === "confirmed" },
              { name: localizeTerm(this, "merchelloCustomers_marketingOptInSingle", "Single opt-in"), value: "single", selected: this._marketingStatus === "single" },
              { name: localizeTerm(this, "merchelloCustomers_marketingOptInPending", "Pending confirmation"), value: "pending", selected: this._marketingStatus === "pending" },
              { name: localizeTerm(this, "merchelloCustomers_marketingStatusNotSubscribed", "Not subscribed"), value: "unsubscribed", selected: this._marketingStatus === "unsubscribed" },
            ]}
            @change=${(e: Event) =>
              this._applyFilterChange(() => (this._marketingStatus = (e.target as HTMLSelectElement).value ?? ""))}>
          </uui-select>
        </div>

        <div class="filter-field">
          <label for="cl-filter-tag">${localizeTerm(this, "merchelloCustomers_filterTag", "Tag")}</label>
          <uui-select
            id="cl-filter-tag"
            label=${localizeTerm(this, "merchelloCustomers_filterTag", "Tag")}
            .options=${[
              { name: allOption, value: "", selected: !this._tagFilter },
              ...Array.from(new Set([...tags, ...(this._tagFilter ? [this._tagFilter] : [])])).map((tag) => ({
                name: tag,
                value: tag,
                selected: this._tagFilter === tag,
              })),
            ]}
            @change=${(e: Event) =>
              this._applyFilterChange(() => (this._tagFilter = (e.target as HTMLSelectElement).value ?? ""))}>
          </uui-select>
        </div>

        <div class="filter-field">
          <label for="cl-filter-segment">${localizeTerm(this, "merchelloCustomers_filterSegment", "Segment")}</label>
          <uui-select
            id="cl-filter-segment"
            label=${localizeTerm(this, "merchelloCustomers_filterSegment", "Segment")}
            .options=${[
              { name: allOption, value: "", selected: !this._segmentIdFilter },
              ...segments.map((seg) => ({
                name: seg.name,
                value: seg.id,
                selected: this._segmentIdFilter === seg.id,
              })),
            ]}
            @change=${(e: Event) =>
              this._applyFilterChange(() => (this._segmentIdFilter = (e.target as HTMLSelectElement).value ?? ""))}>
          </uui-select>
        </div>

        <div class="filter-field">
          <label for="cl-filter-country">${localizeTerm(this, "merchelloCommon_country", "Country")}</label>
          <uui-select
            id="cl-filter-country"
            label=${localizeTerm(this, "merchelloCommon_country", "Country")}
            .options=${[
              { name: allOption, value: "", selected: !this._countryCodeFilter },
              ...countries.map((c) => ({
                name: c.label.includes(`(${c.value})`) ? c.label : `${c.label} (${c.value})`,
                value: c.value,
                selected: this._countryCodeFilter === c.value,
              })),
            ]}
            @change=${(e: Event) =>
              this._applyFilterChange(() => (this._countryCodeFilter = (e.target as HTMLSelectElement).value ?? ""))}>
          </uui-select>
        </div>

        <div class="filter-field">
          <label for="cl-filter-flagged">${localizeTerm(this, "merchelloCustomers_flaggedBadge", "Flagged")}</label>
          <uui-select
            id="cl-filter-flagged"
            label=${localizeTerm(this, "merchelloCustomers_flaggedBadge", "Flagged")}
            .options=${[
              { name: allOption, value: "", selected: this._flaggedFilter === "" },
              { name: yesOption, value: "true", selected: this._flaggedFilter === "true" },
              { name: noOption, value: "false", selected: this._flaggedFilter === "false" },
            ]}
            @change=${(e: Event) =>
              this._applyFilterChange(() => (this._flaggedFilter = ((e.target as HTMLSelectElement).value as BooleanFilterValue) ?? ""))}>
          </uui-select>
        </div>

        <div class="filter-field">
          <label for="cl-filter-tax">${localizeTerm(this, "merchelloCustomers_taxExempt", "Tax exempt")}</label>
          <uui-select
            id="cl-filter-tax"
            label=${localizeTerm(this, "merchelloCustomers_taxExempt", "Tax exempt")}
            .options=${[
              { name: allOption, value: "", selected: this._taxExemptFilter === "" },
              { name: yesOption, value: "true", selected: this._taxExemptFilter === "true" },
              { name: noOption, value: "false", selected: this._taxExemptFilter === "false" },
            ]}
            @change=${(e: Event) =>
              this._applyFilterChange(() => (this._taxExemptFilter = ((e.target as HTMLSelectElement).value as BooleanFilterValue) ?? ""))}>
          </uui-select>
        </div>

        <div class="filter-field">
          <label for="cl-filter-terms">${localizeTerm(this, "merchelloCustomers_accountTerms", "Account terms")}</label>
          <uui-select
            id="cl-filter-terms"
            label=${localizeTerm(this, "merchelloCustomers_accountTerms", "Account terms")}
            .options=${[
              { name: allOption, value: "", selected: this._accountTermsFilter === "" },
              { name: yesOption, value: "true", selected: this._accountTermsFilter === "true" },
              { name: noOption, value: "false", selected: this._accountTermsFilter === "false" },
            ]}
            @change=${(e: Event) =>
              this._applyFilterChange(() => (this._accountTermsFilter = ((e.target as HTMLSelectElement).value as BooleanFilterValue) ?? ""))}>
          </uui-select>
        </div>

        <div class="filter-field">
          <label for="cl-filter-account">${localizeTerm(this, "merchelloCustomers_accountStatusFilter", "Member account")}</label>
          <uui-select
            id="cl-filter-account"
            label=${localizeTerm(this, "merchelloCustomers_accountStatusFilter", "Member account")}
            .options=${[
              { name: allOption, value: "", selected: this._memberAccountFilter === "" },
              { name: localizeTerm(this, "merchelloCustomers_accountStatusLinked", "Linked account"), value: "true", selected: this._memberAccountFilter === "true" },
              { name: localizeTerm(this, "merchelloCustomers_accountStatusUnlinked", "No account"), value: "false", selected: this._memberAccountFilter === "false" },
            ]}
            @change=${(e: Event) =>
              this._applyFilterChange(() => (this._memberAccountFilter = ((e.target as HTMLSelectElement).value as BooleanFilterValue) ?? ""))}>
          </uui-select>
        </div>

        <div class="filter-field filter-field--toggle">
          <uui-toggle
            label=${localizeTerm(this, "merchelloCustomers_showAnonymisedCustomers", "Show anonymised customers")}
            .checked=${this._includeAnonymized}
            @change=${(e: Event) =>
              this._applyFilterChange(() => (this._includeAnonymized = (e.target as HTMLInputElement).checked))}>
            ${localizeTerm(this, "merchelloCustomers_showAnonymised", "Show anonymised")}
          </uui-toggle>
        </div>

        ${this._getActiveFilterCount() > 0
          ? html`
              <div class="filter-field filter-field--actions">
                <uui-button
                  look="secondary"
                  label=${localizeTerm(this, "merchelloCommon_clearFilters", "Clear filters")}
                  @click=${this._handleClearAllFilters}>
                  ${localizeTerm(this, "merchelloCommon_clearFilters", "Clear filters")}
                </uui-button>
              </div>
            `
          : nothing}
      </div>
    `;
  }

  private _renderBulkActionsBar(): unknown {
    if (this._selectedCustomers.size === 0) return nothing;
    const count = this._selectedCustomers.size;
    const manualSegments = (this._filterOptions?.segments ?? []).filter((s) => s.segmentType === "Manual");

    return html`
      <div class="bulk-actions-bar" role="region" aria-label=${localizeTerm(this, "merchelloCustomers_bulkActionsRegion", "Bulk customer actions")}>
        <div class="bulk-actions-row">
          <div class="bulk-selection-summary">
            <strong>${localizeTerm(this, "merchelloCustomers_selectedCount", "%0% selected", count)}</strong>
            <uui-button
              compact
              look="secondary"
              label=${localizeTerm(this, "merchelloCustomers_clearSelection", "Clear selection")}
              @click=${() => {
                this._selectedCustomers = new Set();
                this._activeBulkPanel = "none";
              }}>
              ${localizeTerm(this, "merchelloCommon_clear", "Clear")}
            </uui-button>
          </div>

          <div class="bulk-action-buttons">
            ${this._canWriteCustomers
              ? html`
                  <uui-button
                    compact
                    look=${this._activeBulkPanel === "tags" ? "primary" : "secondary"}
                    label=${localizeTerm(this, "merchelloCustomers_bulkTag", "Bulk tag")}
                    ?disabled=${this._isRunningBulkAction}
                    @click=${() => (this._activeBulkPanel = this._activeBulkPanel === "tags" ? "none" : "tags")}>
                    <uui-icon name="icon-tags"></uui-icon>
                    ${localizeTerm(this, "merchelloCustomers_bulkTag", "Bulk tag")}
                  </uui-button>
                  <uui-button
                    compact
                    look=${this._activeBulkPanel === "segments" ? "primary" : "secondary"}
                    label=${localizeTerm(this, "merchelloCustomers_bulkSegment", "Segment")}
                    ?disabled=${this._isRunningBulkAction}
                    @click=${() => (this._activeBulkPanel = this._activeBulkPanel === "segments" ? "none" : "segments")}>
                    <uui-icon name="icon-filter"></uui-icon>
                    ${localizeTerm(this, "merchelloCustomers_bulkSegment", "Segment")}
                  </uui-button>
                  <uui-button
                    compact
                    look="secondary"
                    label=${localizeTerm(this, "merchelloCustomers_sendActivationInvites", "Send activation invites")}
                    ?disabled=${this._isRunningBulkAction}
                    @click=${() => void this._handleOpenAccountActivationModal("selected")}>
                    <uui-icon name="icon-message"></uui-icon>
                    ${localizeTerm(this, "merchelloCustomers_sendActivationInvites", "Send activation invites")}
                  </uui-button>
                `
              : nothing}
            ${this._canExportCustomers
              ? html`
                  <uui-button
                    compact
                    look="secondary"
                    label=${localizeTerm(this, "merchelloCustomers_exportCsv", "Export CSV")}
                    ?disabled=${this._isExporting}
                    @click=${() => void this._handleExportCsv(true)}>
                    <uui-icon name="icon-download-alt"></uui-icon>
                    ${this._isExporting
                      ? localizeTerm(this, "merchelloCustomers_exporting", "Exporting...")
                      : localizeTerm(this, "merchelloCustomers_exportCsv", "Export CSV")}
                  </uui-button>
                `
              : nothing}
          </div>
        </div>

        ${this._activeBulkPanel === "tags" && this._canWriteCustomers
          ? html`
              <div class="bulk-panel">
                <div class="bulk-panel-fields">
                  <div class="bulk-field">
                    <label>${localizeTerm(this, "merchelloCustomers_addTagsLabel", "Add tags")}</label>
                    <merchello-tag-input
                      data-bulk-tags="add"
                      .tags=${this._bulkAddTags}
                      .suggestions=${this._filterOptions?.tags ?? []}
                      placeholder=${localizeTerm(this, "merchelloCustomers_addTagsPlaceholder", "Add tags...")}
                      @tags-changed=${(e: CustomEvent<{ tags: string[] }>) => {
                        this._bulkAddTags = e.detail.tags;
                      }}>
                    </merchello-tag-input>
                  </div>
                  <div class="bulk-field">
                    <label>${localizeTerm(this, "merchelloCustomers_removeTagsLabel", "Remove tags")}</label>
                    <merchello-tag-input
                      data-bulk-tags="remove"
                      .tags=${this._bulkRemoveTags}
                      .suggestions=${this._filterOptions?.tags ?? []}
                      placeholder=${localizeTerm(this, "merchelloCustomers_removeTagsPlaceholder", "Remove tags...")}
                      @tags-changed=${(e: CustomEvent<{ tags: string[] }>) => {
                        this._bulkRemoveTags = e.detail.tags;
                      }}>
                    </merchello-tag-input>
                  </div>
                </div>
                <div class="bulk-panel-actions">
                  <uui-button
                    look="primary"
                    color="positive"
                    compact
                    label=${localizeTerm(this, "merchelloCustomers_applyTagChanges", "Apply tags")}
                    ?disabled=${this._isRunningBulkAction}
                    @click=${() => void this._handleBulkApplyTags()}>
                    ${localizeTerm(this, "merchelloCustomers_applyTagChanges", "Apply tags")}
                  </uui-button>
                </div>
              </div>
            `
          : nothing}

        ${this._activeBulkPanel === "segments" && this._canWriteCustomers
          ? html`
              <div class="bulk-panel">
                ${manualSegments.length === 0
                  ? html`<span class="muted">${localizeTerm(this, "merchelloCustomers_noManualSegmentsHint", "Create a manual segment first to add or remove customers in bulk.")}</span>`
                  : html`
                      <div class="bulk-segment-controls">
                        <uui-select
                          label=${localizeTerm(this, "merchelloCustomers_selectManualSegment", "Select manual segment")}
                          .options=${manualSegments.map((seg) => ({
                            name: seg.name,
                            value: seg.id,
                            selected: this._bulkSegmentId === seg.id,
                          }))}
                          @change=${(e: Event) => {
                            this._bulkSegmentId = (e.target as HTMLSelectElement).value ?? "";
                          }}>
                        </uui-select>
                        <uui-button
                          look="primary"
                          color="positive"
                          compact
                          label=${localizeTerm(this, "merchelloCustomers_addToSegment", "Add to segment")}
                          ?disabled=${this._isRunningBulkAction || !this._bulkSegmentId}
                          @click=${() => void this._handleBulkUpdateSegment("add")}>
                          ${localizeTerm(this, "merchelloCustomers_addToSegment", "Add to segment")}
                        </uui-button>
                        <uui-button
                          look="secondary"
                          color="danger"
                          compact
                          label=${localizeTerm(this, "merchelloCustomers_removeFromSegment", "Remove from segment")}
                          ?disabled=${this._isRunningBulkAction || !this._bulkSegmentId}
                          @click=${() => void this._handleBulkUpdateSegment("remove")}>
                          ${localizeTerm(this, "merchelloCustomers_removeFromSegment", "Remove from segment")}
                        </uui-button>
                      </div>
                    `}
              </div>
            `
          : nothing}
      </div>
    `;
  }

  private _renderSearchBox(): unknown {
    const activeFilterCount = this._getActiveFilterCount();

    return html`
      <div class="filters">
        <div class="filters-top">
          <div class="search-box">
            <uui-input
              type="search"
              placeholder=${localizeTerm(this, "merchelloCustomers_searchByNameOrEmail", "Search by name or email")}
              .value=${this._pendingSearchTerm}
              @input=${this._handleSearchInput}
              label=${localizeTerm(this, "merchelloCustomers_searchCustomers", "Search customers")}>
              <uui-icon name="icon-search" slot="prepend"></uui-icon>
              ${this._pendingSearchTerm
                ? html`
                    <uui-button
                      slot="append"
                      compact
                      look="secondary"
                      label=${localizeTerm(this, "merchelloCustomers_clearSearch", "Clear search")}
                      @click=${this._handleSearchClear}>
                      <uui-icon name="icon-wrong"></uui-icon>
                    </uui-button>
                  `
                : nothing}
            </uui-input>
          </div>
          <div class="header-actions">
            <uui-button
              look=${this._showFilters || activeFilterCount > 0 ? "primary" : "secondary"}
              label=${localizeTerm(this, "merchelloCommon_filters", "Filters")}
              @click=${() => (this._showFilters = !this._showFilters)}>
              <uui-icon name="icon-filter"></uui-icon>
              ${localizeTerm(this, "merchelloCommon_filters", "Filters")}
              ${activeFilterCount > 0 ? html`<span class="filter-count-badge">${activeFilterCount}</span>` : nothing}
            </uui-button>
            <merchello-bulk-actions-slot
              target="customers"
              .selectedIds=${Array.from(this._selectedCustomers)}
              .storeId=${getActiveStoreId() ?? null}
              @merchello-bulk-action=${() => {
                this._selectedCustomers = new Set();
                void this._loadCustomers();
              }}
            ></merchello-bulk-actions-slot>
            ${this._canExportCustomers
              ? html`
                  <uui-button
                    look="secondary"
                    label=${localizeTerm(this, "merchelloCustomers_exportCsv", "Export CSV")}
                    ?disabled=${this._isExporting}
                    @click=${() => void this._handleExportCsv(false)}>
                    <uui-icon name="icon-download-alt"></uui-icon>
                    ${this._isExporting
                      ? localizeTerm(this, "merchelloCustomers_exporting", "Exporting...")
                      : localizeTerm(this, "merchelloCustomers_exportCsv", "Export CSV")}
                  </uui-button>
                `
              : nothing}
            ${this._canWriteCustomers
              ? html`
                  <uui-button
                    look="secondary"
                    label=${localizeTerm(this, "merchelloCustomers_sendActivationInvites", "Send activation invites")}
                    @click=${() => void this._handleOpenAccountActivationModal("bulk")}>
                    <uui-icon name="icon-message"></uui-icon>
                    ${localizeTerm(this, "merchelloCustomers_sendActivationInvites", "Send activation invites")}
                  </uui-button>
                  <uui-button
                    look="secondary"
                    label=${localizeTerm(this, "merchelloCustomers_mergeCustomers", "Merge customers")}
                    @click=${this._handleMergeCustomers}>
                    ${localizeTerm(this, "merchelloCustomers_mergeCustomers", "Merge customers")}
                  </uui-button>
                  <uui-button
                    look="primary"
                    color="positive"
                    label=${localizeTerm(this, "merchelloCustomers_addCustomer", "Add customer")}
                    @click=${this._handleCreateCustomer}>
                    <uui-icon name="icon-add"></uui-icon>
                    ${localizeTerm(this, "merchelloCustomers_addCustomer", "Add customer")}
                  </uui-button>
                `
              : nothing}
          </div>
        </div>
        ${this._renderFilterBar()}
        ${this._renderActiveFilterChips()}
      </div>
    `;
  }

  private _toggleCustomerSelection(customerId: string, checked: boolean): void {
    const next = new Set(this._selectedCustomers);
    if (checked) {
      if (next.size >= MAX_BULK_SELECTION && !next.has(customerId)) {
        this.#notificationContext?.peek("warning", {
          data: {
            headline: localizeTerm(this, "merchelloCustomers_bulkLimitHeadline", "Selection limit reached"),
            message: localizeTerm(
              this,
              "merchelloCustomers_bulkLimitMessage",
              "You can select up to %0% customers at a time for bulk actions.",
              MAX_BULK_SELECTION,
            ),
          },
        });
        this.requestUpdate();
        return;
      }
      next.add(customerId);
    } else {
      next.delete(customerId);
    }
    this._selectedCustomers = next;
    if (next.size === 0) {
      this._activeBulkPanel = "none";
    }
  }

  private _toggleAllCustomers(checked: boolean): void {
    const next = new Set(this._selectedCustomers);
    if (checked) {
      let capped = false;
      for (const customer of this._customers) {
        if (next.has(customer.id)) continue;
        if (next.size >= MAX_BULK_SELECTION) {
          capped = true;
          break;
        }
        next.add(customer.id);
      }
      if (capped) {
        this.#notificationContext?.peek("warning", {
          data: {
            headline: localizeTerm(this, "merchelloCustomers_bulkLimitHeadline", "Selection limit reached"),
            message: localizeTerm(
              this,
              "merchelloCustomers_bulkLimitMessage",
              "You can select up to %0% customers at a time for bulk actions.",
              MAX_BULK_SELECTION,
            ),
          },
        });
      }
    } else {
      for (const customer of this._customers) {
        next.delete(customer.id);
      }
    }
    this._selectedCustomers = next;
    if (next.size === 0) {
      this._activeBulkPanel = "none";
    }
  }

  private _renderSortableHeader(column: CustomerSortBy, label: string, extraClass = ""): unknown {
    const isSorted = this._sortBy === column;
    return html`
      <uui-table-head-cell class=${extraClass} aria-sort=${this._getAriaSort(column)}>
        <button
          type="button"
          class="sort-button ${isSorted ? "sort-button--active" : ""}"
          @click=${() => this._handleSort(column)}>
          <span>${label}</span>
          <uui-icon
            class="sort-icon ${isSorted ? "sort-icon--active" : ""}"
            name=${isSorted ? (this._sortDir === "asc" ? "icon-arrow-up" : "icon-arrow-down") : "icon-arrow-down"}>
          </uui-icon>
        </button>
      </uui-table-head-cell>
    `;
  }

  private _renderCustomerRow(customer: CustomerListItemDto): unknown {
    const customerName = this._getCustomerName(customer);
    const isSelected = this._selectedCustomers.has(customer.id);
    const detailHref = getCustomerDetailHref(customer.id);
    const marketingMeta = getMarketingStatusMeta(this, customer);
    const tags = customer.tags ?? [];
    const visibleTags = tags.slice(0, 3);
    const remainingTags = tags.length - visibleTags.length;

    return html`
      <uui-table-row
        class="clickable"
        tabindex="0"
        @click=${(e: Event) => this._handleRowClick(e, customer)}
        @keydown=${(e: KeyboardEvent) => this._handleRowKeydown(e, customer)}>
        <uui-table-cell class="select-cell" @click=${(e: Event) => e.stopPropagation()}>
          <uui-checkbox
            aria-label=${localizeTerm(this, "merchelloCustomers_selectNamedItem", "Select %0%", customerName)}
            .checked=${live(isSelected)}
            @change=${(e: Event) =>
              this._toggleCustomerSelection(customer.id, (e.target as HTMLInputElement).checked)}
          ></uui-checkbox>
        </uui-table-cell>
        <uui-table-cell>
          <div class="customer-info">
            <div class="customer-name-row">
              <a
                href=${detailHref}
                class="customer-name-link"
                aria-label=${localizeTerm(this, "merchelloCustomers_openProfileFor", "Open profile for %0%", customerName)}>
                ${customerName}
              </a>
              ${customer.isFlagged
                ? html`<span class="status-pill status-pill--danger">${localizeTerm(this, "merchelloCustomers_flaggedBadge", "Flagged")}</span>`
                : nothing}
              ${customer.isAnonymized
                ? html`<span class="status-pill status-pill--warning">${localizeTerm(this, "merchelloCustomers_anonymisedBadge", "Anonymised")}</span>`
                : customer.memberKey
                  ? html`<span class="status-pill status-pill--positive">${localizeTerm(this, "merchelloCustomers_memberLinkedBadge", "Account")}</span>`
                  : customer.accountActivationInviteSentAtUtc
                    ? html`<span class="status-pill status-pill--warning">${localizeTerm(this, "merchelloCustomers_invitePendingBadge", "Invite pending")}</span>`
                    : nothing}
            </div>
          </div>
        </uui-table-cell>
        <uui-table-cell>
          <div class="email-cell">
            <span>${customer.email}</span>
            ${customer.email && !customer.isAnonymized
              ? html`
                  <uui-button
                    look="secondary"
                    compact
                    label=${localizeTerm(this, "merchelloCustomers_copyEmailAddress", "Copy email %0%", customer.email)}
                    title=${localizeTerm(this, "merchelloCustomers_copyEmail", "Copy email")}
                    @click=${(e: Event) => void this._handleCopyEmail(e, customer.email!)}>
                    <uui-icon name="icon-documents"></uui-icon>
                  </uui-button>
                `
              : nothing}
          </div>
        </uui-table-cell>
        <uui-table-cell>
          <span class="location-text">${this._formatLocation(customer)}</span>
        </uui-table-cell>
        <uui-table-cell>
          <span class="marketing-badge marketing-badge--${marketingMeta.variant}">${marketingMeta.label}</span>
        </uui-table-cell>
        <uui-table-cell>
          ${visibleTags.length > 0
            ? html`
                <div class="tags-cell">
                  ${visibleTags.map((tag) => html`<span class="tag-pill">${tag}</span>`)}
                  ${remainingTags > 0 ? html`<span class="tag-pill tag-pill--more">+${remainingTags}</span>` : nothing}
                </div>
              `
            : html`<span class="muted">—</span>`}
        </uui-table-cell>
        <uui-table-cell>
          <div class="terms-cell">
            ${customer.hasAccountTerms
              ? html`
                  <span class="status-pill status-pill--neutral">
                    ${customer.paymentTermsDays
                      ? localizeTerm(this, "merchelloCustomers_netDays", "Net %0%", customer.paymentTermsDays)
                      : localizeTerm(this, "merchelloCustomers_accountBadge", "Account")}
                  </span>
                `
              : nothing}
            ${customer.taxExempt
              ? html`<span class="status-pill status-pill--neutral">${localizeTerm(this, "merchelloCustomers_taxExempt", "Tax exempt")}</span>`
              : nothing}
            ${!customer.hasAccountTerms && !customer.taxExempt ? html`<span class="muted">—</span>` : nothing}
          </div>
        </uui-table-cell>
        <uui-table-cell
          class="numeric-col"
          title=${localizeTerm(
            this,
            "merchelloCustomers_ordersCellTooltip",
            "Active and completed orders (click orders icon to view all including cancelled)",
          )}>
          ${formatNumber(customer.orderCount, 0)}
        </uui-table-cell>
        <uui-table-cell class="numeric-col">
          ${formatCurrency(customer.totalSpend ?? 0, customer.currencyCode || getCurrencyCode())}
        </uui-table-cell>
        <uui-table-cell>${formatShortDate(customer.dateCreated)}</uui-table-cell>
        <uui-table-cell class="actions-col">
          <div class="actions-cell">
            <uui-button
              look="secondary"
              compact
              href=${detailHref}
              label=${localizeTerm(this, "merchelloCustomers_openProfileFor", "Open profile for %0%", customerName)}>
              <uui-icon name="icon-user"></uui-icon>
            </uui-button>
            ${this._canReadOrders
              ? html`
                  <uui-button
                    look="secondary"
                    compact
                    ?disabled=${!customer.email}
                    title=${customer.email
                      ? localizeTerm(this, "merchelloCustomers_viewOrdersForCustomer", "View orders for %0%", customerName)
                      : localizeTerm(this, "merchelloCustomers_noEmailAddress", "Customer has no email address")}
                    label=${customer.email
                      ? localizeTerm(this, "merchelloCustomers_viewOrdersForCustomer", "View orders for %0%", customerName)
                      : localizeTerm(this, "merchelloCustomers_noEmailOnFile", "No email address on file")}
                    @click=${() => this._handleViewOrders(customer)}>
                    <uui-icon name="icon-receipt-dollar"></uui-icon>
                  </uui-button>
                `
              : nothing}
          </div>
        </uui-table-cell>
      </uui-table-row>
    `;
  }

  private _renderCustomersTable(): unknown {
    const allSelected =
      this._customers.length > 0 && this._customers.every((c) => this._selectedCustomers.has(c.id));
    const partiallySelected =
      this._customers.some((c) => this._selectedCustomers.has(c.id)) && !allSelected;
    return html`
      <div class="table-container">
        <uui-table class="customers-table">
          <uui-table-head>
            <uui-table-head-cell class="select-cell" @click=${(e: Event) => e.stopPropagation()}>
              <uui-checkbox
                aria-label=${localizeTerm(this, "merchelloCustomers_selectAllCustomers", "Select all customers")}
                .checked=${live(allSelected)}
                .indeterminate=${live(partiallySelected)}
                @change=${(e: Event) => this._toggleAllCustomers((e.target as HTMLInputElement).checked)}
              ></uui-checkbox>
            </uui-table-head-cell>
            ${this._renderSortableHeader("name", localizeTerm(this, "merchelloCommon_name", "Name"))}
            ${this._renderSortableHeader("email", localizeTerm(this, "merchelloCommon_email", "Email"))}
            <uui-table-head-cell>${localizeTerm(this, "merchelloCustomers_locationColumn", "Location")}</uui-table-head-cell>
            <uui-table-head-cell>${localizeTerm(this, "merchelloCustomers_marketingColumn", "Marketing")}</uui-table-head-cell>
            <uui-table-head-cell>${localizeTerm(this, "merchelloCustomers_tagsColumn", "Tags")}</uui-table-head-cell>
            <uui-table-head-cell>${localizeTerm(this, "merchelloCustomers_termsColumn", "Terms")}</uui-table-head-cell>
            ${this._renderSortableHeader("orders", localizeTerm(this, "merchello_orders", "Orders"), "numeric-col")}
            ${this._renderSortableHeader("totalSpend", localizeTerm(this, "merchelloCustomers_ltvColumn", "Lifetime spend"), "numeric-col")}
            ${this._renderSortableHeader("dateCreated", localizeTerm(this, "merchelloCommon_created", "Created"))}
            <uui-table-head-cell class="actions-col actions-header">${localizeTerm(this, "merchelloCommon_actions", "Actions")}</uui-table-head-cell>
          </uui-table-head>
          ${this._customers.map((customer) => this._renderCustomerRow(customer))}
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
    if (this._customers.length === 0) {
      return this._renderEmptyState();
    }
    return this._renderCustomersTable();
  }

  override render() {
    return html`
      <umb-body-layout header-fit-height main-no-padding>
        <div class="customers-container layout-container">
          ${this._renderSearchBox()}
          ${this._renderBulkActionsBar()}
          ${this._renderContent()}

          ${this._customers.length > 0 && !this._isLoading
            ? html`
                <merchello-pagination
                  .state=${this._getPaginationState()}
                  .disabled=${this._isLoading}
                  @page-change=${this._handlePageChange}>
                </merchello-pagination>
              `
            : nothing}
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

      .search-box uui-input {
        max-width: 420px;
      }

      .filter-count-badge {
        display: inline-flex;
        align-items: center;
        justify-content: center;
        min-width: 18px;
        height: 18px;
        padding: 0 5px;
        margin-inline-start: 6px;
        border-radius: 999px;
        font-size: 0.72rem;
        font-weight: 700;
        background: var(--uui-color-surface);
        color: var(--uui-color-text);
      }

      .filter-panel {
        display: grid;
        grid-template-columns: repeat(auto-fill, minmax(185px, 1fr));
        gap: var(--uui-size-space-3);
        padding: var(--uui-size-space-4);
        margin-top: var(--uui-size-space-3);
        background: var(--uui-color-surface);
        border: 1px solid var(--uui-color-border);
        border-radius: var(--uui-border-radius);
        align-items: end;
      }

      .filter-field {
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-1);
      }

      .filter-field label {
        font-size: var(--uui-type-small-size);
        font-weight: 600;
        color: var(--uui-color-text-alt);
      }

      .filter-field uui-select {
        width: 100%;
      }

      .filter-field--toggle {
        justify-content: center;
        padding-bottom: 4px;
      }

      .filter-field--actions {
        align-items: flex-end;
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
        align-items: center;
        justify-content: space-between;
        gap: var(--uui-size-space-3);
        flex-wrap: wrap;
      }

      .bulk-selection-summary,
      .bulk-action-buttons {
        display: flex;
        align-items: center;
        gap: var(--uui-size-space-2);
        flex-wrap: wrap;
      }

      .bulk-panel {
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-3);
        padding-top: var(--uui-size-space-3);
        border-top: 1px solid var(--uui-color-border);
      }

      .bulk-panel-fields {
        display: grid;
        grid-template-columns: repeat(auto-fit, minmax(260px, 1fr));
        gap: var(--uui-size-space-3);
      }

      .bulk-field {
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-1);
      }

      .bulk-field label {
        font-size: var(--uui-type-small-size);
        font-weight: 600;
        color: var(--uui-color-text-alt);
      }

      .bulk-panel-actions,
      .bulk-segment-controls {
        display: flex;
        align-items: center;
        gap: var(--uui-size-space-2);
        flex-wrap: wrap;
      }

      .bulk-segment-controls uui-select {
        min-width: 240px;
      }

      .table-container {
        overflow-x: auto;
        background: var(--uui-color-surface);
        border: 1px solid var(--uui-color-border);
        border-radius: var(--uui-border-radius);
      }

      .customers-table {
        width: 100%;
      }

      .select-cell {
        width: 44px;
      }

      .sort-button {
        display: inline-flex;
        align-items: center;
        gap: 4px;
        background: none;
        border: none;
        padding: 0;
        font: inherit;
        font-weight: 600;
        color: inherit;
        cursor: pointer;
      }

      .numeric-col .sort-button {
        justify-content: flex-end;
        width: 100%;
      }

      .sort-icon {
        font-size: 0.75rem;
        opacity: 0.25;
        transition: opacity 0.15s ease;
      }

      .sort-button:hover .sort-icon,
      .sort-icon--active {
        opacity: 1;
      }

      .sort-button:hover,
      .sort-button--active {
        color: var(--uui-color-interactive);
      }

      .sort-button:focus-visible {
        outline: 2px solid var(--uui-color-focus);
        outline-offset: 2px;
        border-radius: var(--uui-border-radius);
      }

      .active-filters-bar {
        display: flex;
        align-items: center;
        flex-wrap: wrap;
        gap: var(--uui-size-space-2);
        margin-top: var(--uui-size-space-3);
      }

      .active-filter-chip {
        display: inline-flex;
        align-items: center;
        gap: 6px;
        padding: 3px 8px 3px 10px;
        border-radius: 999px;
        background: var(--uui-color-surface);
        border: 1px solid var(--uui-color-border);
        font-size: var(--uui-type-small-size);
        color: var(--uui-color-text);
      }

      .chip-dismiss {
        display: inline-flex;
        align-items: center;
        justify-content: center;
        width: 18px;
        height: 18px;
        border: none;
        background: transparent;
        color: var(--uui-color-text-alt);
        border-radius: 50%;
        cursor: pointer;
        padding: 0;
      }

      .chip-dismiss:hover {
        background: var(--uui-color-surface-emphasis);
        color: var(--uui-color-danger);
      }

      .chip-dismiss:focus-visible {
        outline: 2px solid var(--uui-color-focus);
        outline-offset: 1px;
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

      .email-cell {
        display: inline-flex;
        align-items: center;
        gap: var(--uui-size-space-2);
      }

      uui-table-head-cell,
      uui-table-cell {
        white-space: nowrap;
      }

      .numeric-col {
        text-align: end;
        font-variant-numeric: tabular-nums;
      }

      .customer-info {
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-1);
      }

      .customer-name-row {
        display: flex;
        align-items: center;
        gap: var(--uui-size-space-2);
      }

      .status-pill {
        display: inline-block;
        padding: 2px 8px;
        border-radius: 10px;
        font-size: 0.72rem;
        font-weight: 600;
        line-height: 1.3;
      }

      .status-pill--warning {
        background: var(--merchello-color-warning-status-background, #8a6500);
        color: #fff;
      }

      .status-pill--danger {
        background: var(--uui-color-danger-standalone);
        color: var(--uui-color-danger-contrast);
      }

      .status-pill--neutral {
        background: var(--uui-color-surface-alt);
        color: var(--uui-color-text);
        border: 1px solid var(--uui-color-border);
      }

      .tags-cell,
      .terms-cell {
        display: inline-flex;
        align-items: center;
        gap: 4px;
        flex-wrap: nowrap;
      }

      .tag-pill {
        display: inline-block;
        padding: 2px 7px;
        border-radius: 999px;
        font-size: 0.72rem;
        background: var(--uui-color-surface-alt);
        color: var(--uui-color-text);
        border: 1px solid var(--uui-color-border);
      }

      .tag-pill--more {
        font-weight: 600;
        color: var(--uui-color-text-alt);
      }

      .location-text {
        color: var(--uui-color-text);
      }

      .muted {
        color: var(--uui-color-text-alt);
      }

      .marketing-badge {
        display: inline-block;
        padding: 2px 8px;
        border-radius: 12px;
        font-size: 0.75rem;
        font-weight: 600;
      }

      .marketing-badge--confirmed {
        background: var(--uui-color-positive-standalone);
        color: var(--uui-color-positive-contrast);
      }

      .marketing-badge--single {
        background: color-mix(in srgb, var(--uui-color-positive) 16%, var(--uui-color-surface));
        color: var(--uui-color-positive-emphasis, var(--uui-color-positive));
        border: 1px solid color-mix(in srgb, var(--uui-color-positive) 35%, transparent);
      }

      .marketing-badge--pending {
        background: var(--merchello-color-warning-status-background, #8a6500);
        color: #fff;
      }

      .marketing-badge--unsubscribed {
        background: var(--uui-color-surface-alt);
        color: var(--uui-color-text-alt);
        border: 1px solid var(--uui-color-border);
      }

      .customer-name-link {
        font-weight: 600;
        color: var(--uui-color-interactive);
        text-decoration: none;
      }

      .customer-name-link:hover {
        text-decoration: underline;
      }

      .customer-name-link:focus-visible {
        outline: 2px solid var(--uui-color-focus);
        outline-offset: 2px;
        border-radius: var(--uui-border-radius);
      }

      .actions-header {
        text-align: end;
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
        padding: var(--uui-size-space-4);
        background: var(--uui-color-danger-standalone);
        color: var(--uui-color-danger-contrast);
        border-radius: var(--uui-border-radius);
        margin-bottom: var(--uui-size-space-4);
        justify-content: space-between;
        flex-wrap: wrap;
      }

      .error-banner uui-icon {
        flex-shrink: 0;
      }
    `,
  ];
}

export default MerchelloCustomersListElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-customers-list": MerchelloCustomersListElement;
  }
}
