import { LitElement, html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, property, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import type {
  CustomerPreviewDto,
  SegmentCriteriaDto,
  SegmentMatchMode,
  SegmentStatisticsDto,
} from "@customers/types/segment.types.js";
import type { PaginationState, PageChangeEventDetail } from "@shared/types/pagination.types.js";
import { MerchelloApi } from "@api/merchello-api.js";
import { formatCurrency, formatNumber } from "@shared/utils/formatting.js";
import { getCurrencyCode } from "@api/store-settings.js";
import { getCustomerDetailHref, navigateToCustomerDetail } from "@shared/utils/navigation.js";
import { MERCHELLO_STORE_CHANGED_EVENT } from "@stores/services/active-store.store.js";
import { localizeTerm } from "@localization/utils/localize.js";
import { merchelloTableStyles } from "@shared/styles/table.styles.js";
import "@shared/components/pagination.element.js";
import "@shared/components/merchello-empty-state.element.js";

@customElement("merchello-segment-preview")
export class MerchelloSegmentPreviewElement extends UmbElementMixin(LitElement) {
  @property({ type: String }) segmentId = "";
  @property({ type: Boolean }) liveMode = false;
  @property({ type: Boolean }) compact = false;
  @property({ type: String }) fullPreviewHref = "";
  @property({ type: Array }) criteria: SegmentCriteriaDto[] = [];
  @property({ type: String }) matchMode: SegmentMatchMode = "All";

  @state() private _customers: CustomerPreviewDto[] = [];
  @state() private _statistics: SegmentStatisticsDto | null = null;
  @state() private _isLoading = false;
  @state() private _isLoadingStats = false;
  @state() private _errorMessage: string | null = null;
  @state() private _validationMessages: string[] = [];
  @state() private _page = 1;
  @state() private _pageSize = 25;
  @state() private _totalItems = 0;
  @state() private _totalPages = 0;

  #isConnected = false;
  #previewRequestId = 0;
  #statsRequestId = 0;
  #debounceTimer?: ReturnType<typeof setTimeout>;
  #lastCriteriaSignature = "";

  #handleStoreChanged = (): void => {
    this._page = 1;
    this._handleRefresh();
  };

  override connectedCallback(): void {
    super.connectedCallback();
    this.#isConnected = true;
    window.addEventListener(MERCHELLO_STORE_CHANGED_EVENT, this.#handleStoreChanged);
    this._triggerInitialLoad();
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    this.#isConnected = false;
    window.removeEventListener(MERCHELLO_STORE_CHANGED_EVENT, this.#handleStoreChanged);
    if (this.#debounceTimer) {
      clearTimeout(this.#debounceTimer);
      this.#debounceTimer = undefined;
    }
  }

  override updated(changedProperties: Map<string, unknown>): void {
    if (this.liveMode) {
      if (
        changedProperties.has("liveMode") ||
        changedProperties.has("criteria") ||
        changedProperties.has("matchMode")
      ) {
        const signature = JSON.stringify({
          criteria: this.criteria ?? [],
          matchMode: this.matchMode,
        });
        if (signature !== this.#lastCriteriaSignature) {
          this.#lastCriteriaSignature = signature;
          this._page = 1;
          this._scheduleLivePreview();
        }
      }
      return;
    }

    if (changedProperties.has("segmentId") && this.segmentId) {
      this._page = 1;
      void this._loadSavedPreview();
      void this._loadSavedStatistics();
    }
  }

  private _triggerInitialLoad(): void {
    if (this.liveMode) {
      this.#lastCriteriaSignature = JSON.stringify({
        criteria: this.criteria ?? [],
        matchMode: this.matchMode,
      });
      void this._loadLivePreview();
    } else if (this.segmentId) {
      void this._loadSavedPreview();
      void this._loadSavedStatistics();
    }
  }

  private _scheduleLivePreview(): void {
    if (this.#debounceTimer) {
      clearTimeout(this.#debounceTimer);
    }

    if (!this.criteria || this.criteria.length === 0) {
      this._customers = [];
      this._statistics = null;
      this._totalItems = 0;
      this._totalPages = 0;
      this._validationMessages = [];
      this._errorMessage = null;
      this._isLoading = false;
      this._isLoadingStats = false;
      return;
    }

    this.#debounceTimer = setTimeout(() => {
      this.#debounceTimer = undefined;
      void this._loadLivePreview();
    }, 350);
  }

  private async _loadLivePreview(): Promise<void> {
    if (!this.criteria || this.criteria.length === 0) {
      this._customers = [];
      this._statistics = null;
      this._totalItems = 0;
      this._totalPages = 0;
      this._validationMessages = [];
      this._errorMessage = null;
      this._isLoading = false;
      this._isLoadingStats = false;
      return;
    }

    const requestId = ++this.#previewRequestId;
    this._isLoading = true;
    this._isLoadingStats = true;
    this._errorMessage = null;

    const { data, error } = await MerchelloApi.previewSegmentCriteria({
      criteria: this.criteria,
      matchMode: this.matchMode,
      page: this._page,
      pageSize: this._pageSize,
    });

    if (!this.#isConnected || requestId !== this.#previewRequestId) return;

    if (error) {
      this._errorMessage = error.message;
      this._validationMessages = [];
      this._isLoading = false;
      this._isLoadingStats = false;
      return;
    }

    if (data) {
      if (!data.isValid) {
        this._validationMessages = data.errors ?? [];
        this._customers = [];
        this._statistics = null;
        this._totalItems = 0;
        this._totalPages = 0;
      } else {
        this._validationMessages = [];
        this._customers = data.items;
        this._statistics = data.statistics;
        this._totalItems = data.totalItems;
        this._totalPages = data.totalPages;
      }
    }

    this._isLoading = false;
    this._isLoadingStats = false;
  }

  private async _loadSavedPreview(): Promise<void> {
    if (!this.segmentId) return;

    const requestId = ++this.#previewRequestId;
    this._isLoading = true;
    this._errorMessage = null;
    this._validationMessages = [];

    const { data, error } = await MerchelloApi.previewSegmentMatches(
      this.segmentId,
      this._page,
      this._pageSize,
    );

    if (!this.#isConnected || requestId !== this.#previewRequestId) return;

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

  private async _loadSavedStatistics(): Promise<void> {
    if (!this.segmentId) return;

    const requestId = ++this.#statsRequestId;
    this._isLoadingStats = true;

    const { data, error } = await MerchelloApi.getSegmentStatistics(this.segmentId);

    if (!this.#isConnected || requestId !== this.#statsRequestId) return;

    if (error) {
      this._isLoadingStats = false;
      return;
    }

    this._statistics = data ?? null;
    this._isLoadingStats = false;
  }

  private _handleRefresh(): void {
    if (this.liveMode) {
      void this._loadLivePreview();
    } else {
      void this._loadSavedPreview();
      void this._loadSavedStatistics();
    }
  }

  private _handlePageChange(e: CustomEvent<PageChangeEventDetail>): void {
    this._page = e.detail.page;
    if (this.liveMode) {
      void this._loadLivePreview();
    } else {
      void this._loadSavedPreview();
    }
  }

  private _isAnchorClick(event: Event): boolean {
    const interactiveTags = new Set(["A", "BUTTON", "UUI-BUTTON"]);
    return event
      .composedPath()
      .some((node) => node instanceof HTMLElement && interactiveTags.has(node.tagName));
  }

  private _handleRowClick(event: Event, customer: CustomerPreviewDto): void {
    if (this._isAnchorClick(event)) return;
    navigateToCustomerDetail(customer.id);
  }

  private _handleRowKeydown(event: KeyboardEvent, customer: CustomerPreviewDto): void {
    if (event.key !== "Enter" && event.key !== " ") return;
    if (this._isAnchorClick(event)) return;
    event.preventDefault();
    navigateToCustomerDetail(customer.id);
  }

  private _getPaginationState(): PaginationState {
    return {
      page: this._page,
      pageSize: this._pageSize,
      totalItems: this._totalItems,
      totalPages: this._totalPages,
    };
  }

  private _formatCurrency(value: number): string {
    return formatCurrency(value, getCurrencyCode());
  }

  private _renderStatisticsCard(wrapInBox = true): unknown {
    if (this.liveMode && (!this.criteria || this.criteria.length === 0)) {
      return nothing;
    }

    if (this._validationMessages.length > 0) {
      return nothing;
    }

    if (this._isLoadingStats && !this._statistics) {
      const loadingContent = html`<div class="stats-loading"><uui-loader></uui-loader></div>`;
      return wrapInBox ? html`<uui-box>${loadingContent}</uui-box>` : loadingContent;
    }

    if (!this._statistics) {
      return nothing;
    }

    const grid = html`
      <div class="statistics-grid">
        <div class="stat-card">
          <div class="stat-value">${formatNumber(this._statistics.totalMembers, 0)}</div>
          <div class="stat-label">${localizeTerm(this, "merchelloCustomers_totalMembers", "Total members")}</div>
        </div>
        <div class="stat-card">
          <div class="stat-value">${formatNumber(this._statistics.activeMembers, 0)}</div>
          <div class="stat-label">${localizeTerm(this, "merchelloCustomers_activeMembers", "Active members")}</div>
        </div>
        <div class="stat-card">
          <div class="stat-value">${this._formatCurrency(this._statistics.totalRevenue)}</div>
          <div class="stat-label">${localizeTerm(this, "merchelloCustomers_totalRevenue", "Total revenue")}</div>
        </div>
        <div class="stat-card">
          <div class="stat-value">${this._formatCurrency(this._statistics.averageOrderValue)}</div>
          <div class="stat-label">${localizeTerm(this, "merchelloCustomers_fieldAverageOrderValue", "Average order value")}</div>
        </div>
      </div>
    `;

    return wrapInBox ? html`<uui-box>${grid}</uui-box>` : grid;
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
          compact
          look="secondary"
          label=${localizeTerm(this, "merchelloCommon_retry", "Retry")}
          @click=${this._handleRefresh}>
          ${localizeTerm(this, "merchelloCommon_retry", "Retry")}
        </uui-button>
      </div>
    `;
  }

  private _renderValidationState(): unknown {
    return html`
      <div class="validation-banner" role="status">
        <uui-icon name="icon-info"></uui-icon>
        <div>
          <strong>${localizeTerm(this, "merchelloCustomers_completeCriteriaToPreview", "Complete your criteria to preview matches")}</strong>
          <ul class="validation-list">
            ${this._validationMessages.map((msg) => html`<li>${msg}</li>`)}
          </ul>
        </div>
      </div>
    `;
  }

  private _renderEmptyState(): unknown {
    if (this.liveMode && (!this.criteria || this.criteria.length === 0)) {
      return html`
        <merchello-empty-state
          icon="icon-filter"
          headline=${localizeTerm(this, "merchelloCustomers_addCriteriaToPreviewHeadline", "Add criteria to preview")}
          message=${localizeTerm(
            this,
            "merchelloCustomers_addCriteriaToPreviewMessage",
            "Add at least one condition above to preview matching customers before saving.",
          )}>
        </merchello-empty-state>
      `;
    }

    return html`
      <merchello-empty-state
        icon="icon-users"
        headline=${localizeTerm(this, "merchelloCustomers_noMatchingCustomers", "No matching customers")}
        message=${localizeTerm(
          this,
          "merchelloCustomers_noMatchingCustomersDescription",
          "No customers currently match the defined criteria.",
        )}>
      </merchello-empty-state>
    `;
  }

  private _renderCustomerRow(customer: CustomerPreviewDto): unknown {
    const displayName = customer.name || customer.email || localizeTerm(this, "merchelloCustomers_notAvailable", "N/A");
    const detailHref = getCustomerDetailHref(customer.id);

    return html`
      <uui-table-row
        class="clickable"
        tabindex="0"
        @click=${(e: Event) => this._handleRowClick(e, customer)}
        @keydown=${(e: KeyboardEvent) => this._handleRowKeydown(e, customer)}>
        <uui-table-cell>
          <a href=${detailHref} class="customer-link">${displayName}</a>
        </uui-table-cell>
        <uui-table-cell>${customer.email}</uui-table-cell>
        <uui-table-cell class="numeric-col">${formatNumber(customer.orderCount, 0)}</uui-table-cell>
        <uui-table-cell class="numeric-col">${this._formatCurrency(customer.totalSpend)}</uui-table-cell>
      </uui-table-row>
    `;
  }

  private _renderCustomersTable(): unknown {
    return html`
      <div class="table-container">
        <uui-table class="customers-table">
          <uui-table-head>
            <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_name", "Name")}</uui-table-head-cell>
            <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_email", "Email")}</uui-table-head-cell>
            <uui-table-head-cell class="numeric-col">${localizeTerm(this, "merchello_orders", "Orders")}</uui-table-head-cell>
            <uui-table-head-cell class="numeric-col">${localizeTerm(this, "merchelloCustomers_fieldTotalSpend", "Total spend")}</uui-table-head-cell>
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
    if (this._validationMessages.length > 0) {
      return this._renderValidationState();
    }
    if (this._customers.length === 0) {
      return this._renderEmptyState();
    }
    return this._renderCustomersTable();
  }

  override render() {
    const showHeader = !this.liveMode || (this.criteria && this.criteria.length > 0 && this._validationMessages.length === 0);

    if (this.compact) {
      return html`
        <uui-box headline=${localizeTerm(this, "merchelloCustomers_livePreviewHeadline", "Live preview")}>
          <div class="preview-container">
            ${showHeader
              ? html`
                  <div class="header-actions">
                    <span class="matching-count">
                      ${this._totalItems === 1
                        ? localizeTerm(this, "merchelloCustomers_matchingCustomersSingular", "%0% customer matches the criteria", formatNumber(this._totalItems, 0))
                        : localizeTerm(this, "merchelloCustomers_matchingCustomersPlural", "%0% customers match the criteria", formatNumber(this._totalItems, 0))}
                    </span>
                    <div class="compact-actions">
                      ${this.fullPreviewHref
                        ? html`
                            <uui-button
                              compact
                              look="secondary"
                              href=${this.fullPreviewHref}
                              label=${localizeTerm(this, "merchelloCustomers_viewMatchingCustomers", "View matching customers")}>
                              ${localizeTerm(this, "merchelloCustomers_viewMatchingCustomers", "View matching customers")}
                            </uui-button>
                          `
                        : nothing}
                      <uui-button
                        compact
                        look="secondary"
                        label=${localizeTerm(this, "merchelloCustomers_refreshPreview", "Refresh preview")}
                        @click=${this._handleRefresh}
                        ?disabled=${this._isLoading}>
                        <uui-icon name="icon-sync"></uui-icon>
                      </uui-button>
                    </div>
                  </div>
                `
              : nothing}

            ${this._isLoading && !this._statistics
              ? this._renderLoadingState()
              : this._errorMessage
                ? this._renderErrorState()
                : this._validationMessages.length > 0
                  ? this._renderValidationState()
                  : !this.criteria || this.criteria.length === 0
                    ? this._renderEmptyState()
                    : this._renderStatisticsCard(false)}
          </div>
        </uui-box>
      `;
    }

    return html`
      <div class="preview-container">
        ${this._renderStatisticsCard()}

        ${showHeader
          ? html`
              <div class="header-actions">
                <span class="matching-count">
                  ${this._totalItems === 1
                    ? localizeTerm(this, "merchelloCustomers_matchingCustomersSingular", "%0% customer matches the criteria", formatNumber(this._totalItems, 0))
                    : localizeTerm(this, "merchelloCustomers_matchingCustomersPlural", "%0% customers match the criteria", formatNumber(this._totalItems, 0))}
                </span>
                <uui-button
                  look="secondary"
                  label=${localizeTerm(this, "merchelloCustomers_refreshPreview", "Refresh preview")}
                  @click=${this._handleRefresh}
                  ?disabled=${this._isLoading}>
                  <uui-icon name="icon-sync"></uui-icon>
                  ${localizeTerm(this, "merchelloCustomers_refreshPreview", "Refresh preview")}
                </uui-button>
              </div>
            `
          : nothing}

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
    `;
  }

  static override readonly styles = [
    merchelloTableStyles,
    css`
      :host {
        display: block;
      }

      .preview-container {
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-4);
      }

      .compact-actions {
        display: flex;
        align-items: center;
        gap: var(--uui-size-space-2);
      }

      .customer-link:focus-visible {
        outline: 2px solid var(--uui-color-focus);
        outline-offset: 2px;
        border-radius: var(--uui-border-radius);
      }

      .statistics-grid {
        display: grid;
        grid-template-columns: repeat(auto-fit, minmax(150px, 1fr));
        gap: var(--uui-size-space-4);
      }

      .stat-card {
        text-align: center;
        padding: var(--uui-size-space-3);
      }

      .stat-value {
        font-size: var(--uui-type-h3-size);
        font-weight: 700;
        color: var(--uui-color-interactive);
        font-variant-numeric: tabular-nums;
      }

      .stat-label {
        font-size: var(--uui-type-small-size);
        color: var(--uui-color-text-alt);
        margin-top: var(--uui-size-space-1);
      }

      .stats-loading {
        display: flex;
        justify-content: center;
        padding: var(--uui-size-space-4);
      }

      .header-actions {
        display: flex;
        justify-content: space-between;
        align-items: center;
        gap: var(--uui-size-space-3);
        flex-wrap: wrap;
      }

      .matching-count {
        font-weight: 500;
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

      uui-table-head-cell,
      uui-table-cell {
        white-space: nowrap;
      }

      .numeric-col {
        text-align: end;
        font-variant-numeric: tabular-nums;
      }

      .customer-link {
        font-weight: 600;
        color: var(--uui-color-interactive);
        text-decoration: none;
      }

      .customer-link:hover {
        text-decoration: underline;
      }

      .loading {
        display: flex;
        justify-content: center;
        padding: var(--uui-size-space-6);
      }

      .validation-banner {
        display: flex;
        gap: var(--uui-size-space-3);
        align-items: flex-start;
        padding: var(--uui-size-space-4);
        background: var(--uui-color-surface-alt);
        border: 1px solid var(--uui-color-border);
        border-radius: var(--uui-border-radius);
        color: var(--uui-color-text);
      }

      .validation-list {
        margin: var(--uui-size-space-2) 0 0;
        padding-inline-start: var(--uui-size-space-4);
        font-size: var(--uui-type-small-size);
        color: var(--uui-color-text-alt);
      }

      .error-banner {
        display: flex;
        gap: var(--uui-size-space-3);
        align-items: center;
        padding: var(--uui-size-space-4);
        background: var(--uui-color-danger-standalone);
        color: var(--uui-color-danger-contrast);
        border-radius: var(--uui-border-radius);
      }

      .error-banner uui-icon,
      .validation-banner uui-icon {
        flex-shrink: 0;
      }
    `,
  ];
}

declare global {
  interface HTMLElementTagNameMap {
    "merchello-segment-preview": MerchelloSegmentPreviewElement;
  }
}
