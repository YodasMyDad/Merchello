import { LitElement, html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { MerchelloApi } from "@api/merchello-api.js";
import {
  FulfilmentSyncType,
  type FulfilmentSyncLogDto,
  type FulfilmentSyncLogPageDto,
  type FulfilmentSyncStatus,
  type FulfilmentProviderOptionDto,
} from "@fulfilment-providers/types/fulfilment-providers.types.js";
import { formatDate } from "@shared/utils/formatting.js";
import { localizeStatusLabel, localizeTerm } from "@localization/utils/localize.js";

@customElement("merchello-sync-logs-list")
export class MerchelloSyncLogsListElement extends UmbElementMixin(LitElement) {
  @state() private _logs: FulfilmentSyncLogDto[] = [];
  @state() private _providers: FulfilmentProviderOptionDto[] = [];
  @state() private _isLoading = true;
  @state() private _errorMessage: string | null = null;

  // Pagination
  @state() private _page = 1;
  @state() private _pageSize = 20;
  @state() private _totalItems = 0;
  @state() private _totalPages = 0;

  // Filters
  @state() private _filterProviderConfigId: string = "";
  @state() private _filterSyncType: string = "";
  @state() private _filterStatus: string = "";

  #isConnected = false;

  override connectedCallback(): void {
    super.connectedCallback();
    this.#isConnected = true;
    this._loadProviders();
    this._loadLogs();
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    this.#isConnected = false;
  }

  private async _loadProviders(): Promise<void> {
    const { data } = await MerchelloApi.getFulfilmentProviderOptions();
    if (this.#isConnected && data) {
      this._providers = data;
    }
  }

  private async _loadLogs(): Promise<void> {
    this._isLoading = true;
    this._errorMessage = null;

    const params: {
      providerConfigurationId?: string;
      syncType?: FulfilmentSyncType;
      status?: FulfilmentSyncStatus;
      page: number;
      pageSize: number;
    } = {
      page: this._page,
      pageSize: this._pageSize,
    };

    if (this._filterProviderConfigId) {
      params.providerConfigurationId = this._filterProviderConfigId;
    }
    if (this._filterSyncType) {
      params.syncType = parseInt(this._filterSyncType, 10) as FulfilmentSyncType;
    }
    if (this._filterStatus) {
      params.status = parseInt(this._filterStatus, 10) as FulfilmentSyncStatus;
    }

    const { data, error } = await MerchelloApi.getFulfilmentSyncLogs(params);

    if (!this.#isConnected) return;

    if (error) {
      this._errorMessage = error.message;
      this._isLoading = false;
      return;
    }

    const result = data as FulfilmentSyncLogPageDto;
    this._logs = result.items;
    this._totalItems = result.totalItems;
    this._totalPages = result.totalPages;
    this._isLoading = false;
  }

  private _handleFilterChange(): void {
    this._page = 1;
    this._loadLogs();
  }

  private _handlePageChange(newPage: number): void {
    if (newPage < 1 || newPage > this._totalPages) return;
    this._page = newPage;
    this._loadLogs();
  }


  private _formatSyncType(log: FulfilmentSyncLogDto): string {
    switch (log.syncType) {
      case FulfilmentSyncType.ProductsOut:
        return localizeTerm(this, "merchelloFulfilment_syncTypeProductsOut", "Products Out");
      case FulfilmentSyncType.InventoryIn:
        return localizeTerm(this, "merchelloFulfilment_syncTypeInventoryIn", "Inventory In");
      default:
        return log.syncTypeLabel;
    }
  }

  override render() {
    return html`
      <uui-box headline=${localizeTerm(this, "merchelloFulfilment_syncHistory", "Sync History")}>
        ${this._renderFilters()}

        ${this._isLoading
          ? html`<div class="loading"><uui-loader></uui-loader></div>`
          : this._errorMessage
            ? html`
                <div class="error-message">
                  <uui-icon name="icon-alert"></uui-icon>
                  ${this._errorMessage}
                  <uui-button
                    look="secondary"
                    label=${localizeTerm(this, "merchelloCommon_retry", "Retry")}
                    @click=${() => this._loadLogs()}>
                    ${localizeTerm(this, "merchelloCommon_retry", "Retry")}
                  </uui-button>
                </div>
              `
            : this._logs.length === 0
              ? html`<p class="empty-message">${localizeTerm(this, "merchelloFulfilment_noSyncLogs", "No sync logs found.")}</p>`
              : html`
                  ${this._renderTable()}
                  ${this._renderPagination()}
                `}
      </uui-box>
    `;
  }

  private _renderFilters() {
    return html`
      <div class="filters">
        <div class="filter-row">
          <div class="filter-item">
            <uui-label for="sync-log-provider-filter">${localizeTerm(this, "merchelloFulfilment_provider", "Provider")}</uui-label>
            <uui-select
              id="sync-log-provider-filter"
              label=${localizeTerm(this, "merchelloFulfilment_providerFilter", "Provider filter")}
              .options=${[
                {
                  name: localizeTerm(this, "merchelloFulfilment_allProviders", "All Providers"),
                  value: "",
                  selected: this._filterProviderConfigId === "",
                },
                ...this._providers.map((p) => ({
                  name: p.displayName,
                  value: p.configurationId,
                  selected: p.configurationId === this._filterProviderConfigId,
                })),
              ]}
              @change=${(e: Event) => {
                this._filterProviderConfigId = (e.target as HTMLSelectElement).value;
                this._handleFilterChange();
              }}
            ></uui-select>
          </div>

          <div class="filter-item">
            <uui-label for="sync-log-type-filter">${localizeTerm(this, "merchelloFulfilment_syncType", "Sync Type")}</uui-label>
            <uui-select
              id="sync-log-type-filter"
              label=${localizeTerm(this, "merchelloFulfilment_syncTypeFilter", "Sync type filter")}
              .options=${[
                {
                  name: localizeTerm(this, "merchelloFulfilment_allTypes", "All Types"),
                  value: "",
                  selected: this._filterSyncType === "",
                },
                {
                  name: localizeTerm(this, "merchelloFulfilment_syncTypeProductsOut", "Products Out"),
                  value: "0",
                  selected: this._filterSyncType === "0",
                },
                {
                  name: localizeTerm(this, "merchelloFulfilment_syncTypeInventoryIn", "Inventory In"),
                  value: "1",
                  selected: this._filterSyncType === "1",
                },
              ]}
              @change=${(e: Event) => {
                this._filterSyncType = (e.target as HTMLSelectElement).value;
                this._handleFilterChange();
              }}
            ></uui-select>
          </div>

          <div class="filter-item">
            <uui-label for="sync-log-status-filter">${localizeTerm(this, "merchelloCommon_status", "Status")}</uui-label>
            <uui-select
              id="sync-log-status-filter"
              label=${localizeTerm(this, "merchelloFulfilment_syncStatusFilter", "Sync status filter")}
              .options=${[
                {
                  name: localizeTerm(this, "merchelloFulfilment_allStatuses", "All Statuses"),
                  value: "",
                  selected: this._filterStatus === "",
                },
                { name: localizeTerm(this, "merchelloStatus_pending", "Pending"), value: "0", selected: this._filterStatus === "0" },
                { name: localizeTerm(this, "merchelloStatus_running", "Running"), value: "1", selected: this._filterStatus === "1" },
                { name: localizeTerm(this, "merchelloStatus_completed", "Completed"), value: "2", selected: this._filterStatus === "2" },
                { name: localizeTerm(this, "merchelloStatus_failed", "Failed"), value: "3", selected: this._filterStatus === "3" },
              ]}
              @change=${(e: Event) => {
                this._filterStatus = (e.target as HTMLSelectElement).value;
                this._handleFilterChange();
              }}
            ></uui-select>
          </div>

          <uui-button
            class="refresh-btn"
            look="secondary"
            label=${localizeTerm(this, "merchelloCommon_refresh", "Refresh")}
            @click=${() => this._loadLogs()}>
            <uui-icon name="icon-refresh"></uui-icon>
            ${localizeTerm(this, "merchelloCommon_refresh", "Refresh")}
          </uui-button>
        </div>
      </div>
    `;
  }

  private _renderTable() {
    return html`
      <uui-table>
        <uui-table-head>
          <uui-table-head-cell>${localizeTerm(this, "merchelloFulfilment_provider", "Provider")}</uui-table-head-cell>
          <uui-table-head-cell>${localizeTerm(this, "merchelloFulfilment_syncType", "Sync Type")}</uui-table-head-cell>
          <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_status", "Status")}</uui-table-head-cell>
          <uui-table-head-cell>${localizeTerm(this, "merchelloFulfilment_items", "Items")}</uui-table-head-cell>
          <uui-table-head-cell>${localizeTerm(this, "merchelloFulfilment_started", "Started")}</uui-table-head-cell>
          <uui-table-head-cell>${localizeTerm(this, "merchelloStatus_completed", "Completed")}</uui-table-head-cell>
        </uui-table-head>
        ${this._logs.map(
          (log) => html`
            <uui-table-row>
              <uui-table-cell>${log.providerDisplayName ?? localizeTerm(this, "merchelloCommon_unknown", "Unknown")}</uui-table-cell>
              <uui-table-cell>
                <span class="sync-type-badge">${this._formatSyncType(log)}</span>
              </uui-table-cell>
              <uui-table-cell>
                <div class="status-cell">
                  <span class="status-badge ${log.statusCssClass}">
                    ${localizeStatusLabel(this, log.statusLabel, log.statusCssClass)}
                  </span>
                  ${log.errorMessage
                    ? html`
                        <div class="error-detail" title=${log.errorMessage}>
                          <uui-icon name="icon-alert"></uui-icon>
                          <span>${log.errorMessage}</span>
                        </div>
                      `
                    : nothing}
                </div>
              </uui-table-cell>
              <uui-table-cell>
                <span class="items-summary">
                  ${log.itemsSucceeded}/${log.itemsProcessed}
                  ${log.itemsFailed > 0
                    ? html`<span class="failed-count">${localizeTerm(this, "merchelloFulfilment_failedCount", "(%0% failed)", log.itemsFailed)}</span>`
                    : nothing}
                </span>
              </uui-table-cell>
              <uui-table-cell>${log.startedAt ? formatDate(log.startedAt) : "-"}</uui-table-cell>
              <uui-table-cell>${log.completedAt ? formatDate(log.completedAt) : "-"}</uui-table-cell>
            </uui-table-row>
          `
        )}
      </uui-table>
    `;
  }

  private _renderPagination() {
    if (this._totalPages <= 1) return nothing;
    const rangeStart = (this._page - 1) * this._pageSize + 1;
    const rangeEnd = Math.min(this._page * this._pageSize, this._totalItems);

    return html`
      <div class="pagination">
        <span class="pagination-info">
          ${localizeTerm(this, "merchelloCommon_showingRange", "Showing %0%–%1% of %2%", rangeStart, rangeEnd, this._totalItems)}
        </span>
        <div class="pagination-controls">
          <uui-button
            compact
            look="secondary"
            label=${localizeTerm(this, "merchelloFulfilment_previousPage", "Previous page")}
            ?disabled=${this._page <= 1}
            @click=${() => this._handlePageChange(this._page - 1)}
          >
            ${localizeTerm(this, "merchelloCommon_previous", "Previous")}
          </uui-button>
          <span class="page-number">${localizeTerm(this, "merchelloCommon_pageOf", "Page %0% of %1%", this._page, this._totalPages)}</span>
          <uui-button
            compact
            look="secondary"
            label=${localizeTerm(this, "merchelloFulfilment_nextPage", "Next page")}
            ?disabled=${this._page >= this._totalPages}
            @click=${() => this._handlePageChange(this._page + 1)}
          >
            ${localizeTerm(this, "merchelloCommon_next", "Next")}
          </uui-button>
        </div>
      </div>
    `;
  }

  static override readonly styles = css`
    :host {
      display: block;
    }

    .loading {
      display: flex;
      justify-content: center;
      padding: var(--uui-size-space-5);
    }

    .error-message {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
      padding: var(--uui-size-space-4);
      background: var(--uui-color-danger-standalone);
      color: var(--uui-color-danger-contrast);
      border-radius: var(--uui-border-radius);
      margin-top: var(--uui-size-space-4);
    }

    .empty-message {
      text-align: center;
      color: var(--uui-color-text-alt);
      padding: var(--uui-size-space-5);
      margin: 0;
    }

    .filters {
      padding: 0 0 var(--uui-size-space-4) 0;
      border-bottom: 1px solid var(--uui-color-border);
    }

    .filter-row {
      display: flex;
      gap: var(--uui-size-space-4);
      align-items: flex-end;
      flex-wrap: wrap;
    }

    .filter-item {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-1);
    }

    .filter-item uui-label {
      font-size: 0.75rem;
      color: var(--uui-color-text-alt);
    }

    .filter-item uui-select {
      min-width: 160px;
    }

    .refresh-btn uui-icon {
      margin-inline-end: var(--uui-size-space-1);
    }

    uui-table {
      width: 100%;
    }

    .sync-type-badge {
      display: inline-block;
      padding: 2px 8px;
      font-size: 0.75rem;
      border-radius: var(--uui-border-radius);
      background: var(--uui-color-surface-alt);
    }

    .status-badge {
      display: inline-block;
      padding: 2px 8px;
      font-size: 0.75rem;
      font-weight: 600;
      border-radius: 12px;
    }

    .status-pending {
      background: var(--uui-color-default-standalone);
      color: var(--uui-color-default-contrast);
    }

    .status-running {
      background: var(--merchello-color-warning-status-background, #8a6500);
      color: #fff;
    }

    .status-completed {
      background: var(--uui-color-positive-standalone);
      color: var(--uui-color-positive-contrast);
    }

    .status-failed {
      background: var(--uui-color-danger-standalone);
      color: var(--uui-color-danger-contrast);
    }

    .items-summary {
      font-variant-numeric: tabular-nums;
    }

    .failed-count {
      color: var(--uui-color-danger);
      font-weight: 600;
    }

    .status-cell {
      display: flex;
      flex-direction: column;
      align-items: flex-start;
      gap: var(--uui-size-space-1);
    }

    .error-detail {
      display: inline-flex;
      align-items: flex-start;
      gap: var(--uui-size-space-1);
      color: var(--uui-color-danger);
      font-size: var(--uui-type-small-size);
      line-height: 1.35;
    }

    .error-detail uui-icon {
      flex-shrink: 0;
      margin-top: 2px;
    }

    .pagination {
      display: flex;
      justify-content: space-between;
      align-items: center;
      padding: var(--uui-size-space-4) 0 0 0;
      border-top: 1px solid var(--uui-color-border);
    }

    .pagination-info {
      font-size: 0.875rem;
      color: var(--uui-color-text-alt);
    }

    .pagination-controls {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-3);
    }

    .page-number {
      font-size: 0.875rem;
    }
  `;
}

export default MerchelloSyncLogsListElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-sync-logs-list": MerchelloSyncLogsListElement;
  }
}
