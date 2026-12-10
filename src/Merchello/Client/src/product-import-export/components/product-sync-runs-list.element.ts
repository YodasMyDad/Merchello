import { LitElement, css, html, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import { MerchelloApi } from "@api/merchello-api.js";
import { formatDateTime } from "@shared/utils/formatting.js";
import {
  ProductSyncDirection,
  ProductSyncRunStatus,
  ProductSyncIssueSeverity,
  type ProductSyncIssueDto,
  type ProductSyncIssueQueryParams,
  type ProductSyncRunDto,
  type ProductSyncRunQueryParams,
} from "@product-import-export/types/product-import-export.types.js";
import { localizeStatusLabel, localizeTerm } from "@localization/utils/localize.js";

@customElement("merchello-product-sync-runs-list")
export class MerchelloProductSyncRunsListElement extends UmbElementMixin(LitElement) {
  @state() private _runs: ProductSyncRunDto[] = [];
  @state() private _isLoading = true;
  @state() private _isRefreshing = false;
  @state() private _errorMessage: string | null = null;

  @state() private _directionFilter = "";
  @state() private _statusFilter = "";

  @state() private _page = 1;
  @state() private _pageSize = 50;
  @state() private _totalItems = 0;
  @state() private _totalPages = 0;

  @state() private _expandedRunId: string | null = null;
  @state() private _issuesByRun: Record<string, ProductSyncIssueDto[]> = {};
  @state() private _loadingIssuesRunId: string | null = null;
  @state() private _downloadingRunId: string | null = null;

  #notificationContext?: UmbNotificationContext;
  #pollTimer: ReturnType<typeof setInterval> | null = null;
  #isConnected = false;
  #reloadRequestId = 0;
  #issuesRequestId = 0;

  constructor() {
    super();
    this.consumeContext(UMB_NOTIFICATION_CONTEXT, (context) => {
      this.#notificationContext = context;
    });
  }

  override connectedCallback(): void {
    super.connectedCallback();
    this.#isConnected = true;
    this.reload();

    this.#pollTimer = setInterval(() => {
      if (this._isLoading || this._isRefreshing) return;
      const hasActiveRun = this._runs.some((run) =>
        run.status === ProductSyncRunStatus.Queued || run.status === ProductSyncRunStatus.Running);
      if (hasActiveRun) {
        void this.reload(true);
      }
    }, 5000);
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    this.#isConnected = false;

    if (this.#pollTimer) {
      clearInterval(this.#pollTimer);
      this.#pollTimer = null;
    }
  }

  public async reload(silent = false): Promise<void> {
    const requestId = ++this.#reloadRequestId;

    if (silent) {
      this._isRefreshing = true;
    } else {
      this._isLoading = true;
      this._errorMessage = null;
    }

    const params: ProductSyncRunQueryParams = {
      page: this._page,
      pageSize: this._pageSize,
    };

    if (this._directionFilter !== "") {
      params.direction = parseInt(this._directionFilter, 10) as ProductSyncDirection;
    }
    if (this._statusFilter !== "") {
      params.status = parseInt(this._statusFilter, 10) as ProductSyncRunStatus;
    }

    const { data, error } = await MerchelloApi.getProductSyncRuns(params);
    if (!this.#isConnected || requestId !== this.#reloadRequestId) return;

    if (error || !data) {
      this._errorMessage = error?.message ?? localizeTerm(this, "merchelloImportExport_unableToLoadRunHistory", "Unable to load run history.");
      this._isLoading = false;
      this._isRefreshing = false;
      return;
    }

    this._runs = data.items;
    this._totalItems = data.totalItems;
    this._totalPages = data.totalPages;
    this._isLoading = false;
    this._isRefreshing = false;

    if (this._expandedRunId && !this._runs.some((run) => run.id === this._expandedRunId)) {
      this._expandedRunId = null;
    }
  }

  private _handleFilterChange(): void {
    this._page = 1;
    this.reload();
  }

  private _handlePageChange(page: number): void {
    if (page < 1 || page > this._totalPages) {
      return;
    }

    this._page = page;
    this.reload();
  }

  private _toggleRunDetails(runId: string): void {
    if (this._expandedRunId === runId) {
      this._expandedRunId = null;
      return;
    }

    this._expandedRunId = runId;

    if (!this._issuesByRun[runId]) {
      void this._loadIssues(runId);
    }
  }

  private async _loadIssues(runId: string): Promise<void> {
    const requestId = ++this.#issuesRequestId;
    this._loadingIssuesRunId = runId;

    const params: ProductSyncIssueQueryParams = {
      page: 1,
      pageSize: 200,
    };

    const { data, error } = await MerchelloApi.getProductSyncRunIssues(runId, params);
    if (!this.#isConnected || requestId !== this.#issuesRequestId) return;

    if (error || !data) {
      this._issuesByRun = {
        ...this._issuesByRun,
        [runId]: [],
      };
      this._loadingIssuesRunId = null;

      this.#notificationContext?.peek("warning", {
        data: {
          headline: localizeTerm(this, "merchelloImportExport_unableToLoadIssuesHeadline", "Unable to load issues"),
          message: error?.message ?? localizeTerm(this, "merchelloImportExport_issueDetailsUnavailable", "Issue details are unavailable for this run."),
        },
      });
      return;
    }

    this._issuesByRun = {
      ...this._issuesByRun,
      [runId]: data.items,
    };
    this._loadingIssuesRunId = null;
  }

  private async _downloadExport(run: ProductSyncRunDto): Promise<void> {
    if (this._downloadingRunId) return;
    this._downloadingRunId = run.id;
    const { blob, fileName, error } = await MerchelloApi.downloadProductSyncExport(run.id);
    this._downloadingRunId = null;

    if (error || !blob) {
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(this, "merchelloImportExport_downloadFailedHeadline", "Download failed"),
          message: error?.message ?? localizeTerm(this, "merchelloImportExport_unableToDownloadExportFile", "Unable to download export file."),
        },
      });
      return;
    }

    const url = URL.createObjectURL(blob);
    const link = document.createElement("a");
    link.href = url;
    link.download = fileName ?? `product-sync-${run.id}.csv`;
    document.body.appendChild(link);
    link.addEventListener("click", (event) => event.stopPropagation(), { once: true });
    link.click();
    link.remove();
    URL.revokeObjectURL(url);
  }

  private _getDirectionLabel(direction: ProductSyncDirection): string {
    return direction === ProductSyncDirection.Import
      ? localizeTerm(this, "merchelloCommon_import", "Import")
      : localizeTerm(this, "merchelloCommon_export", "Export");
  }

  private _getProfileLabel(profile: number): string {
    return profile === 0
      ? localizeTerm(this, "merchelloImportExport_profileShopifyStrict", "Shopify Strict")
      : localizeTerm(this, "merchelloImportExport_profileMerchelloExtended", "Merchello Extended");
  }

  private _getStatusColor(statusCssClass: string): "default" | "warning" | "positive" | "danger" {
    if (statusCssClass === "warning" || statusCssClass === "positive" || statusCssClass === "danger") {
      return statusCssClass;
    }
    return "default";
  }

  private _getSeverityColor(severity: ProductSyncIssueSeverity): "default" | "warning" | "danger" {
    if (severity === ProductSyncIssueSeverity.Error) {
      return "danger";
    }

    if (severity === ProductSyncIssueSeverity.Warning) {
      return "warning";
    }

    return "default";
  }

  private _getSeverityLabel(severity: ProductSyncIssueSeverity): string {
    if (severity === ProductSyncIssueSeverity.Error) {
      return localizeTerm(this, "merchelloStatus_error", "Error");
    }

    if (severity === ProductSyncIssueSeverity.Warning) {
      return localizeTerm(this, "merchelloStatus_warning", "Warning");
    }

    return localizeTerm(this, "merchelloImportExport_severityInfo", "Info");
  }

  private _renderIssues(runId: string): unknown {
    if (this._loadingIssuesRunId === runId) {
      return html`<div class="issues-loading"><uui-loader></uui-loader></div>`;
    }

    const issues = this._issuesByRun[runId] ?? [];
    if (issues.length === 0) {
      return html`<p class="issues-empty">
        ${localizeTerm(this, "merchelloImportExport_noIssuesRecorded", "No issues were recorded for this run.")}
      </p>`;
    }

    return html`
      <div class="issues-table-wrap">
        <uui-table>
          <uui-table-head>
            <uui-table-head-cell>${localizeTerm(this, "merchelloImportExport_columnSeverity", "Severity")}</uui-table-head-cell>
            <uui-table-head-cell>${localizeTerm(this, "merchelloImportExport_columnRow", "Row")}</uui-table-head-cell>
            <uui-table-head-cell>${localizeTerm(this, "merchelloImportExport_columnField", "Field")}</uui-table-head-cell>
            <uui-table-head-cell>${localizeTerm(this, "merchelloImportExport_columnMessage", "Message")}</uui-table-head-cell>
          </uui-table-head>
          ${issues.map(
            (issue) => {
              const severityColor = this._getSeverityColor(issue.severity);
              return html`
                <uui-table-row>
                  <uui-table-cell>
                    <uui-tag
                      class=${severityColor === "warning" ? "warning-tag" : ""}
                      color=${severityColor}>
                      ${this._getSeverityLabel(issue.severity)}
                    </uui-tag>
                  </uui-table-cell>
                  <uui-table-cell>${issue.rowNumber ?? "-"}</uui-table-cell>
                  <uui-table-cell>${issue.field ?? "-"}</uui-table-cell>
                  <uui-table-cell>${issue.message}</uui-table-cell>
                </uui-table-row>
              `;
            }
          )}
        </uui-table>
      </div>
    `;
  }

  private _renderTable(): unknown {
    const expandedRun = this._expandedRunId
      ? this._runs.find((run) => run.id === this._expandedRunId)
      : undefined;

    return html`
      <div class="table-wrap">
        <uui-table>
          <uui-table-head>
            <uui-table-head-cell>${localizeTerm(this, "merchelloImportExport_columnRequestedBy", "Requested By")}</uui-table-head-cell>
            <uui-table-head-cell>${localizeTerm(this, "merchelloImportExport_columnDirection", "Direction")}</uui-table-head-cell>
            <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_status", "Status")}</uui-table-head-cell>
            <uui-table-head-cell>${localizeTerm(this, "merchelloImportExport_columnCounters", "Counters")}</uui-table-head-cell>
            <uui-table-head-cell>${localizeTerm(this, "merchelloImportExport_columnStarted", "Started")}</uui-table-head-cell>
            <uui-table-head-cell>${localizeTerm(this, "merchelloImportExport_columnCompleted", "Completed")}</uui-table-head-cell>
            <uui-table-head-cell class="actions-header">${localizeTerm(this, "merchelloCommon_actions", "Actions")}</uui-table-head-cell>
          </uui-table-head>
          ${this._runs.map((run) => {
            const isExpanded = this._expandedRunId === run.id;
            const canDownload = run.direction === ProductSyncDirection.Export &&
              run.status === ProductSyncRunStatus.Completed;
            const isDownloading = this._downloadingRunId === run.id;
            const statusColor = this._getStatusColor(run.statusCssClass);

            return html`
              <uui-table-row class=${isExpanded ? "expanded-row" : ""}>
                <uui-table-cell>
                  <div class="stack">
                    <strong>${run.requestedByUserName ?? localizeTerm(this, "merchelloCommon_unknown", "Unknown")}</strong>
                    <span class="muted">${formatDateTime(run.dateCreatedUtc)}</span>
                  </div>
                </uui-table-cell>
                <uui-table-cell>
                  <div class="stack">
                    <span>${this._getDirectionLabel(run.direction)}</span>
                    <span class="muted">${this._getProfileLabel(run.profile)}</span>
                  </div>
                </uui-table-cell>
                <uui-table-cell>
                  <div class="stack">
                    <uui-tag
                      class=${statusColor === "warning" ? "warning-tag" : ""}
                      color=${statusColor}>
                      ${localizeStatusLabel(this, run.statusLabel, run.statusCssClass)}
                    </uui-tag>
                    ${run.errorMessage
                      ? html`<span class="run-error-inline" title=${run.errorMessage}>${run.errorMessage}</span>`
                      : nothing}
                  </div>
                </uui-table-cell>
                <uui-table-cell>
                  <div class="stack">
                    <span>
                      ${localizeTerm(this, "merchelloImportExport_succeededRatio", "%0%/%1% succeeded", run.itemsSucceeded, run.itemsProcessed)}
                    </span>
                    <span class="muted">
                      ${localizeTerm(
                        this,
                        "merchelloImportExport_failedWarningsErrorsCounts",
                        "%0% failed, %1% warnings, %2% errors",
                        run.itemsFailed,
                        run.warningCount,
                        run.errorCount,
                      )}
                    </span>
                  </div>
                </uui-table-cell>
                <uui-table-cell>${run.startedAtUtc ? formatDateTime(run.startedAtUtc) : "-"}</uui-table-cell>
                <uui-table-cell>${run.completedAtUtc ? formatDateTime(run.completedAtUtc) : "-"}</uui-table-cell>
                <uui-table-cell>
                  <div class="actions actions-right">
                    <uui-button
                      compact
                      look="secondary"
                      label=${isExpanded
                        ? localizeTerm(this, "merchelloImportExport_hideIssues", "Hide issues")
                        : localizeTerm(this, "merchelloImportExport_viewIssues", "View issues")}
                      title=${isExpanded
                        ? localizeTerm(this, "merchelloImportExport_hideIssues", "Hide issues")
                        : localizeTerm(this, "merchelloImportExport_viewIssues", "View issues")}
                      @click=${() => this._toggleRunDetails(run.id)}>
                      <uui-icon name=${isExpanded ? "icon-navigation-up" : "icon-navigation-down"}></uui-icon>
                    </uui-button>
                    ${canDownload
                      ? html`
                          <uui-button
                            compact
                            look="secondary"
                            label=${localizeTerm(this, "merchelloCommon_download", "Download")}
                            title=${localizeTerm(this, "merchelloImportExport_downloadExportCsvAria", "Download export CSV")}
                            ?disabled=${isDownloading}
                            @click=${() => this._downloadExport(run)}>
                            <uui-icon name=${isDownloading ? "icon-hourglass" : "icon-download"}></uui-icon>
                          </uui-button>
                        `
                      : nothing}
                  </div>
                </uui-table-cell>
              </uui-table-row>
            `;
          })}
        </uui-table>
      </div>

      ${expandedRun
        ? html`
            <div class="expanded-issues-panel">
              <div class="expanded-issues-header">
                <strong>
                  ${localizeTerm(
                    this,
                    "merchelloImportExport_issuesPanelHeading",
                    "Issues — %0% (%1%)",
                    this._getDirectionLabel(expandedRun.direction),
                    formatDateTime(expandedRun.dateCreatedUtc),
                  )}
                </strong>
                <uui-button
                  compact
                  look="secondary"
                  label=${localizeTerm(this, "merchelloImportExport_closeIssuesAria", "Close issues")}
                  @click=${() => {
                    this._expandedRunId = null;
                  }}>
                  ${localizeTerm(this, "merchelloCommon_close", "Close")}
                </uui-button>
              </div>
              ${this._renderIssues(expandedRun.id)}
            </div>
          `
        : nothing}
    `;
  }

  private _renderPagination(): unknown {
    if (this._totalPages <= 1) {
      return nothing;
    }

    return html`
      <div class="pagination">
        <span class="muted">
          ${localizeTerm(
            this,
            "merchelloCommon_showingRange",
            "Showing %0%–%1% of %2%",
            (this._page - 1) * this._pageSize + 1,
            Math.min(this._page * this._pageSize, this._totalItems),
            this._totalItems,
          )}
        </span>
        <div class="actions">
          <uui-button
            compact
            look="secondary"
            label=${localizeTerm(this, "merchelloImportExport_previousPageAria", "Previous page")}
            ?disabled=${this._page <= 1}
            @click=${() => this._handlePageChange(this._page - 1)}>
            ${localizeTerm(this, "merchelloCommon_previous", "Previous")}
          </uui-button>
          <span>${localizeTerm(this, "merchelloCommon_pageOf", "Page %0% of %1%", this._page, this._totalPages)}</span>
          <uui-button
            compact
            look="secondary"
            label=${localizeTerm(this, "merchelloImportExport_nextPageAria", "Next page")}
            ?disabled=${this._page >= this._totalPages}
            @click=${() => this._handlePageChange(this._page + 1)}>
            ${localizeTerm(this, "merchelloCommon_next", "Next")}
          </uui-button>
        </div>
      </div>
    `;
  }

  override render() {
    return html`
      <uui-box headline=${localizeTerm(this, "merchello_runHistory", "Run History")}>
        <div class="toolbar">
          <uui-select
            label=${localizeTerm(this, "merchelloImportExport_columnDirection", "Direction")}
            .options=${[
              { name: localizeTerm(this, "merchelloImportExport_allDirections", "All Directions"), value: "", selected: this._directionFilter === "" },
              { name: localizeTerm(this, "merchelloImportExport_importsOption", "Imports"), value: String(ProductSyncDirection.Import), selected: this._directionFilter === String(ProductSyncDirection.Import) },
              { name: localizeTerm(this, "merchelloImportExport_exportsOption", "Exports"), value: String(ProductSyncDirection.Export), selected: this._directionFilter === String(ProductSyncDirection.Export) },
            ]}
            @change=${(event: Event) => {
              this._directionFilter = (event.target as HTMLSelectElement).value;
              this._handleFilterChange();
            }}>
          </uui-select>

          <uui-select
            label=${localizeTerm(this, "merchelloCommon_status", "Status")}
            .options=${[
              { name: localizeTerm(this, "merchelloImportExport_allStatuses", "All Statuses"), value: "", selected: this._statusFilter === "" },
              { name: localizeTerm(this, "merchelloStatus_queued", "Queued"), value: String(ProductSyncRunStatus.Queued), selected: this._statusFilter === String(ProductSyncRunStatus.Queued) },
              { name: localizeTerm(this, "merchelloStatus_running", "Running"), value: String(ProductSyncRunStatus.Running), selected: this._statusFilter === String(ProductSyncRunStatus.Running) },
              { name: localizeTerm(this, "merchelloStatus_completed", "Completed"), value: String(ProductSyncRunStatus.Completed), selected: this._statusFilter === String(ProductSyncRunStatus.Completed) },
              { name: localizeTerm(this, "merchelloStatus_failed", "Failed"), value: String(ProductSyncRunStatus.Failed), selected: this._statusFilter === String(ProductSyncRunStatus.Failed) },
            ]}
            @change=${(event: Event) => {
              this._statusFilter = (event.target as HTMLSelectElement).value;
              this._handleFilterChange();
            }}>
          </uui-select>

          <uui-button
            look="secondary"
            label=${localizeTerm(this, "merchelloImportExport_refreshRunHistoryAria", "Refresh run history")}
            @click=${() => this.reload()}
            ?disabled=${this._isRefreshing}>
            <uui-icon name=${this._isRefreshing ? "icon-hourglass" : "icon-refresh"}></uui-icon>
            ${localizeTerm(this, "merchelloCommon_refresh", "Refresh")}
          </uui-button>
        </div>

        ${this._isLoading
          ? html`<div class="loading"><uui-loader></uui-loader></div>`
          : this._errorMessage
            ? html`
                <div class="error">
                  <uui-icon name="icon-alert"></uui-icon>
                  <span>${this._errorMessage}</span>
                </div>
              `
            : this._runs.length === 0
              ? html`<p class="empty">
                  ${localizeTerm(this, "merchelloImportExport_noRunsForFilters", "No import/export runs found for the selected filters.")}
                </p>`
              : html`${this._renderTable()}${this._renderPagination()}`}
      </uui-box>
    `;
  }

  static override readonly styles = css`
    :host {
      display: block;
    }

    .toolbar {
      display: flex;
      gap: var(--uui-size-space-3);
      align-items: center;
      padding-bottom: var(--uui-size-space-4);
      flex-wrap: wrap;
    }

    .toolbar uui-button uui-icon {
      margin-inline-end: var(--uui-size-space-1);
    }

    .warning-tag {
      --uui-color-warning: var(--merchello-color-warning-status-background, #8a6500);
      --uui-color-warning-contrast: #fff;
    }

    .loading {
      display: flex;
      justify-content: center;
      padding: var(--uui-size-space-5);
    }

    .error {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
      padding: var(--uui-size-space-4);
      border-radius: var(--uui-border-radius);
      background: var(--uui-color-danger-standalone);
      color: var(--uui-color-danger-contrast);
    }

    .empty {
      color: var(--uui-color-text-alt);
      margin: 0;
      padding: var(--uui-size-space-3) 0;
    }

    .table-wrap {
      border: 1px solid var(--uui-color-border);
      border-radius: var(--uui-border-radius);
      overflow-x: auto;
    }

    uui-table {
      width: 100%;
    }

    .stack {
      display: flex;
      flex-direction: column;
      gap: 2px;
    }

    .muted {
      color: var(--uui-color-text-alt);
      font-size: 0.8125rem;
    }

    .actions-header {
      text-align: end;
    }

    .actions {
      display: flex;
      gap: var(--uui-size-space-2);
      align-items: center;
      flex-wrap: wrap;
    }

    .actions-right {
      justify-content: flex-end;
    }

    uui-table-row.expanded-row {
      background: var(--uui-color-surface-emphasis);
    }

    .run-error-inline {
      font-size: 0.75rem;
      color: var(--uui-color-danger);
      max-width: 260px;
      white-space: normal;
      line-height: 1.3;
    }

    .expanded-issues-panel {
      margin-top: var(--uui-size-space-4);
      padding: var(--uui-size-space-4);
      border: 1px solid var(--uui-color-border);
      border-radius: var(--uui-border-radius);
      background: var(--uui-color-surface-alt);
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-3);
    }

    .expanded-issues-header {
      display: flex;
      justify-content: space-between;
      align-items: center;
      gap: var(--uui-size-space-3);
      flex-wrap: wrap;
    }

    .issues-loading {
      display: flex;
      justify-content: center;
      padding: var(--uui-size-space-4);
    }

    .issues-empty {
      color: var(--uui-color-text-alt);
      margin: 0;
      padding: var(--uui-size-space-3) 0;
    }

    .issues-table-wrap {
      border: 1px solid var(--uui-color-border);
      border-radius: var(--uui-border-radius);
      overflow-x: auto;
    }

    .pagination {
      margin-top: var(--uui-size-space-3);
      display: flex;
      justify-content: space-between;
      align-items: center;
      gap: var(--uui-size-space-3);
      flex-wrap: wrap;
    }
  `;
}

export default MerchelloProductSyncRunsListElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-product-sync-runs-list": MerchelloProductSyncRunsListElement;
  }
}
