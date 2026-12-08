import { LitElement, css, html, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import { MerchelloApi } from "@api/merchello-api.js";
import { formatNumber } from "@shared/utils/formatting.js";
import { MERCHELLO_DATA_SYNC_STUDIO_CONTEXT } from "@product-import-export/contexts/product-import-export-workspace.context.js";
import {
  DataSyncDirection,
  DataSyncEntityType,
  DataSyncIssueSeverity,
  type DataSyncIssueDto,
  type DataSyncRunDto,
} from "@product-import-export/types/data-sync.types.js";
import { triggerBlobDownload } from "@product-import-export/utils/data-sync-helpers.js";

@customElement("merchello-data-sync-history-view")
export class MerchelloDataSyncHistoryViewElement extends UmbElementMixin(LitElement) {
  @state() private _runs: DataSyncRunDto[] = [];
  @state() private _page = 1;
  @state() private _totalPages = 1;
  @state() private _entityFilter = "all";
  @state() private _directionFilter = "all";
  @state() private _isLoading = true;
  @state() private _errorMessage: string | null = null;

  @state() private _expandedRunId: string | null = null;
  @state() private _issues: DataSyncIssueDto[] = [];
  @state() private _isLoadingIssues = false;
  @state() private _severityFilter = "all";
  @state() private _busyRunId: string | null = null;
  @state() private _confirmRevertRunId: string | null = null;

  #notificationContext?: UmbNotificationContext;
  #isConnected = false;

  constructor() {
    super();
    this.consumeContext(UMB_NOTIFICATION_CONTEXT, (ctx) => {
      this.#notificationContext = ctx;
    });
    this.consumeContext(MERCHELLO_DATA_SYNC_STUDIO_CONTEXT, (ctx) => {
      if (ctx) {
        this.observe(ctx.liveProgress, (update) => {
          if (!update) return;
          const idx = this._runs.findIndex((r) => r.id === update.runId);
          if (idx >= 0) {
            const copy = [...this._runs];
            copy[idx] = {
              ...copy[idx],
              status: update.status,
              statusLabel: update.statusLabel,
              statusCssClass: update.statusCssClass,
              stageMessage: update.stage,
              itemsProcessed: update.processedItems,
              totalItems: update.totalItems,
              itemsCreated: update.createdCount,
              itemsUpdated: update.updatedCount,
              itemsSkipped: update.skippedCount,
              warningCount: update.warningCount,
              errorCount: update.errorCount,
            };
            this._runs = copy;
          }
        });
      }
    });
  }

  override connectedCallback(): void {
    super.connectedCallback();
    this.#isConnected = true;
    this._loadRuns();
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    this.#isConnected = false;
  }

  private async _loadRuns(): Promise<void> {
    this._isLoading = true;
    this._errorMessage = null;

    const entityType = this._entityFilter === "all" ? undefined : (Number(this._entityFilter) as DataSyncEntityType);
    const direction = this._directionFilter === "all" ? undefined : (Number(this._directionFilter) as DataSyncDirection);

    const { data, error } = await MerchelloApi.getDataSyncRuns({
      entityType,
      direction,
      page: this._page,
      pageSize: 20,
    });

    if (!this.#isConnected) return;
    this._isLoading = false;

    if (error || !data) {
      this._errorMessage = error?.message ?? "Failed to load run history.";
      return;
    }

    this._runs = data.items ?? [];
    this._totalPages = data.totalPages ?? 1;
  }

  private async _toggleExpand(runId: string): Promise<void> {
    if (this._expandedRunId === runId) {
      this._expandedRunId = null;
      this._issues = [];
      return;
    }

    this._expandedRunId = runId;
    this._severityFilter = "all";
    await this._loadIssues(runId);
  }

  private async _loadIssues(runId: string): Promise<void> {
    this._isLoadingIssues = true;
    const severity =
      this._severityFilter === "all" ? undefined : (Number(this._severityFilter) as DataSyncIssueSeverity);
    const { data } = await MerchelloApi.getDataSyncRunIssues(runId, { severity, page: 1, pageSize: 100 });
    if (!this.#isConnected) return;
    this._issues = data?.items ?? [];
    this._isLoadingIssues = false;
  }

  private async _downloadArtifact(run: DataSyncRunDto, kind: "export" | "errors" | "redirects"): Promise<void> {
    const { blob, fileName, error } = await MerchelloApi.downloadDataSyncArtifact(run.id, kind);
    if (!this.#isConnected) return;
    if (error || !blob) {
      this.#notificationContext?.peek("danger", {
        data: { headline: "Download failed", message: error?.message ?? "Artifact unavailable." },
      });
      return;
    }

    triggerBlobDownload(blob, fileName ?? `merchello-${kind}-${run.id}.csv`);
  }

  private async _cancelRun(runId: string): Promise<void> {
    this._busyRunId = runId;
    const { error } = await MerchelloApi.cancelDataSyncRun(runId);
    if (!this.#isConnected) return;
    this._busyRunId = null;
    if (error) {
      this.#notificationContext?.peek("danger", {
        data: { headline: "Cancel failed", message: error.message },
      });
      return;
    }

    await this._loadRuns();
  }

  private async _confirmAndRevertRun(runId: string): Promise<void> {
    this._busyRunId = runId;
    this._confirmRevertRunId = null;
    const { data, error } = await MerchelloApi.revertDataSyncRun(runId);
    if (!this.#isConnected) return;
    this._busyRunId = null;

    if (error || !data) {
      this.#notificationContext?.peek("danger", {
        data: { headline: "Revert failed", message: error?.message ?? "Unable to revert run." },
      });
      return;
    }

    this.#notificationContext?.peek("positive", {
      data: {
        headline: "Run reverted",
        message: data.stageMessage ?? "Imported records were cleanly reverted.",
      },
    });
    await this._loadRuns();
  }

  private _formatDate(iso: string | null): string {
    if (!iso) return "—";
    try {
      return new Date(iso).toLocaleString();
    } catch {
      return iso;
    }
  }

  override render() {
    return html`
      <div class="history-page">
        <uui-box headline="Import &amp; Export Run History">
          <div class="filters-bar">
            <uui-select
              label="Filter by entity type"
              .options=${[
                { name: "All Entities", value: "all", selected: this._entityFilter === "all" },
                { name: "Products", value: String(DataSyncEntityType.Products), selected: this._entityFilter === String(DataSyncEntityType.Products) },
                { name: "Inventory", value: String(DataSyncEntityType.Inventory), selected: this._entityFilter === String(DataSyncEntityType.Inventory) },
                { name: "Customers", value: String(DataSyncEntityType.Customers), selected: this._entityFilter === String(DataSyncEntityType.Customers) },
                { name: "Orders", value: String(DataSyncEntityType.Orders), selected: this._entityFilter === String(DataSyncEntityType.Orders) },
              ]}
              @change=${(e: Event) => {
                this._entityFilter = (e.target as HTMLSelectElement).value;
                this._page = 1;
                this._loadRuns();
              }}>
            </uui-select>

            <uui-select
              label="Filter by direction"
              .options=${[
                { name: "Imports & Exports", value: "all", selected: this._directionFilter === "all" },
                { name: "Imports only", value: String(DataSyncDirection.Import), selected: this._directionFilter === String(DataSyncDirection.Import) },
                { name: "Exports only", value: String(DataSyncDirection.Export), selected: this._directionFilter === String(DataSyncDirection.Export) },
              ]}
              @change=${(e: Event) => {
                this._directionFilter = (e.target as HTMLSelectElement).value;
                this._page = 1;
                this._loadRuns();
              }}>
            </uui-select>

            <uui-button label="Refresh history" look="secondary" @click=${this._loadRuns}>
              <uui-icon name="icon-refresh"></uui-icon>
              Refresh
            </uui-button>
          </div>

          ${this._isLoading
            ? html`<div class="state-box"><uui-loader></uui-loader><span>Loading run history...</span></div>`
            : this._errorMessage
              ? html`<div class="alert-danger" role="alert">${this._errorMessage}</div>`
              : this._runs.length === 0
                ? html`<div class="state-box">No import or export runs recorded yet.</div>`
                : html`
                    <div class="run-list">
                      ${this._runs.map((run) => this._renderRunCard(run))}
                    </div>

                    ${this._totalPages > 1
                      ? html`
                          <div class="pager">
                            <uui-button
                              label="Previous page"
                              look="secondary"
                              ?disabled=${this._page <= 1}
                              @click=${() => {
                                this._page--;
                                this._loadRuns();
                              }}>
                              Previous
                            </uui-button>
                            <span>Page ${this._page} of ${this._totalPages}</span>
                            <uui-button
                              label="Next page"
                              look="secondary"
                              ?disabled=${this._page >= this._totalPages}
                              @click=${() => {
                                this._page++;
                                this._loadRuns();
                              }}>
                              Next
                            </uui-button>
                          </div>
                        `
                      : nothing}
                  `}
        </uui-box>
      </div>
    `;
  }

  private _renderRunCard(run: DataSyncRunDto) {
    const isExpanded = this._expandedRunId === run.id;
    const isBusy = this._busyRunId === run.id;

    return html`
      <div class="run-card">
        <div class="run-card-header">
          <div class="run-meta">
            <div class="run-title-line">
              <span class="status-badge status-${run.statusCssClass}">${run.statusLabel}</span>
              <strong>${run.directionLabel}: ${run.entityTypeLabel}</strong>
              <span class="muted">${run.inputFileName || run.outputFileName || run.sourceAdapterAlias}</span>
            </div>
            <div class="run-sub-line">
              <span>Created: ${this._formatDate(run.dateCreatedUtc)}</span>
              ${run.requestedByUserName ? html`<span>By: ${run.requestedByUserName}</span>` : nothing}
              <span>
                Processed ${formatNumber(run.itemsProcessed, 0)} / ${formatNumber(run.totalItems, 0)}
                (${formatNumber(run.itemsCreated, 0)} created · ${formatNumber(run.itemsUpdated, 0)} updated · ${formatNumber(run.itemsSkipped, 0)} skipped)
              </span>
              ${run.warningCount > 0 ? html`<span class="warn-pill">${formatNumber(run.warningCount, 0)} ${run.warningCount === 1 ? "warning" : "warnings"}</span>` : nothing}
              ${run.errorCount > 0 ? html`<span class="err-pill">${formatNumber(run.errorCount, 0)} ${run.errorCount === 1 ? "error" : "errors"}</span>` : nothing}
            </div>
            ${run.stageMessage ? html`<div class="stage-line">${run.stageMessage}</div>` : nothing}
          </div>

          <div class="run-card-actions">
            ${run.hasExportArtifact
              ? html`
                  <uui-button label="Download export CSV" look="primary" compact @click=${() => this._downloadArtifact(run, "export")}>
                    Export CSV
                  </uui-button>
                `
              : nothing}
            ${run.hasRedirectMap
              ? html`
                  <uui-button label="Download 301 redirect map CSV" look="secondary" compact @click=${() => this._downloadArtifact(run, "redirects")}>
                    301 Redirects
                  </uui-button>
                `
              : nothing}
            ${run.hasErrorReport
              ? html`
                  <uui-button label="Download error report CSV" look="secondary" compact @click=${() => this._downloadArtifact(run, "errors")}>
                    Error CSV
                  </uui-button>
                `
              : nothing}
            ${run.canCancel
              ? html`
                  <uui-button label="Cancel run" look="secondary" color="danger" compact ?disabled=${isBusy} @click=${() => this._cancelRun(run.id)}>
                    Cancel
                  </uui-button>
                `
              : nothing}
            ${run.canRevert
              ? this._confirmRevertRunId === run.id
                ? html`
                    <uui-button label="Confirm revert run" look="primary" color="danger" compact ?disabled=${isBusy} @click=${() => this._confirmAndRevertRun(run.id)}>
                      Confirm Revert
                    </uui-button>
                    <uui-button label="Cancel revert" look="secondary" compact @click=${() => {
                      this._confirmRevertRunId = null;
                    }}>
                      Keep
                    </uui-button>
                  `
                : html`
                    <uui-button label="Revert imported run" look="outline" color="danger" compact ?disabled=${isBusy} @click=${() => {
                      this._confirmRevertRunId = run.id;
                    }}>
                      Revert Run
                    </uui-button>
                  `
              : nothing}
            <uui-button
              label=${isExpanded ? "Hide run details" : "Inspect run details"}
              look="secondary"
              compact
              @click=${() => this._toggleExpand(run.id)}>
              ${isExpanded ? "Hide Details" : "Details"}
            </uui-button>
          </div>
        </div>

        ${isExpanded ? this._renderRunDetails(run) : nothing}
      </div>
    `;
  }

  private _renderRunDetails(run: DataSyncRunDto) {
    return html`
      <div class="run-details">
        ${run.summary
          ? html`
              <div class="summary-chips">
                ${run.summary.bodyHtmlImagesLocalizedCount > 0
                  ? html`<span class="chip">HTML Images Localized: ${formatNumber(run.summary.bodyHtmlImagesLocalizedCount, 0)}</span>`
                  : nothing}
                ${run.summary.addressesSavedCount > 0
                  ? html`<span class="chip">Addresses Saved: ${formatNumber(run.summary.addressesSavedCount, 0)}</span>`
                  : nothing}
                ${run.summary.lineItemsLinkedBySkuCount > 0
                  ? html`<span class="chip">Linked by SKU: ${formatNumber(run.summary.lineItemsLinkedBySkuCount, 0)}</span>`
                  : nothing}
                ${run.summary.lineItemsLinkedByTitleCount > 0
                  ? html`<span class="chip">Linked by Legacy Title: ${formatNumber(run.summary.lineItemsLinkedByTitleCount, 0)}</span>`
                  : nothing}
                ${run.summary.redirectEntriesCount > 0
                  ? html`<span class="chip">301 Redirects: ${formatNumber(run.summary.redirectEntriesCount, 0)}</span>`
                  : nothing}
                ${run.summary.revertedRecordCount > 0
                  ? html`<span class="chip">Reverted Records: ${formatNumber(run.summary.revertedRecordCount, 0)}</span>`
                  : nothing}
              </div>
            `
          : nothing}

        <div class="issues-toolbar">
          <strong>Issues &amp; Diagnostics</strong>
          <select
            class="native-select"
            aria-label="Filter run issues by severity"
            .value=${this._severityFilter}
            @change=${(e: Event) => {
              this._severityFilter = (e.target as HTMLSelectElement).value;
              this._loadIssues(run.id);
            }}>
            <option value="all">All Severities</option>
            <option value=${DataSyncIssueSeverity.Error}>Errors</option>
            <option value=${DataSyncIssueSeverity.Warning}>Warnings</option>
            <option value=${DataSyncIssueSeverity.Info}>Info</option>
          </select>
        </div>

        ${this._isLoadingIssues
          ? html`<uui-loader></uui-loader>`
          : this._issues.length === 0
            ? html`<p class="muted">No issues logged for this run.</p>`
            : html`
                <div class="issue-table-wrap">
                  <uui-table class="clean-table">
                    <uui-table-head>
                      <uui-table-head-cell>Severity</uui-table-head-cell>
                      <uui-table-head-cell>Row</uui-table-head-cell>
                      <uui-table-head-cell>Record</uui-table-head-cell>
                      <uui-table-head-cell>Field</uui-table-head-cell>
                      <uui-table-head-cell>Message</uui-table-head-cell>
                    </uui-table-head>
                    ${this._issues.map(
                      (issue) => html`
                        <uui-table-row>
                          <uui-table-cell><span class="status-badge status-${issue.severityCssClass}">${issue.severityLabel}</span></uui-table-cell>
                          <uui-table-cell>${issue.rowNumber ?? "—"}</uui-table-cell>
                          <uui-table-cell>${issue.entityKey ?? "—"}</uui-table-cell>
                          <uui-table-cell>${issue.field ?? "—"}</uui-table-cell>
                          <uui-table-cell>${issue.message}</uui-table-cell>
                        </uui-table-row>
                      `
                    )}
                  </uui-table>
                </div>
              `}
      </div>
    `;
  }

  static override readonly styles = css`
    :host {
      display: block;
    }

    .history-page {
      padding: var(--uui-size-layout-1);
      max-width: 1440px;
    }

    .filters-bar {
      display: flex;
      gap: var(--uui-size-space-3);
      margin-bottom: var(--uui-size-space-4);
      flex-wrap: wrap;
      align-items: center;
    }

    .native-select {
      padding: 7px 10px;
      border: 1px solid var(--uui-color-border-standalone);
      border-radius: var(--uui-border-radius);
      background: var(--uui-color-surface);
      color: var(--uui-color-text);
      font: inherit;
    }

    .state-box {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-3);
      padding: var(--uui-size-space-5);
      color: var(--uui-color-text-alt);
    }

    .alert-danger {
      padding: var(--uui-size-space-3);
      border-radius: var(--uui-border-radius);
      background: var(--uui-color-danger-standalone);
      color: var(--uui-color-danger-contrast);
    }

    .run-list {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-3);
    }

    .run-card {
      border: 1px solid var(--uui-color-border);
      border-radius: var(--uui-border-radius);
      background: var(--uui-color-surface);
      overflow: hidden;
    }

    .run-card-header {
      padding: var(--uui-size-space-4);
      display: flex;
      justify-content: space-between;
      align-items: flex-start;
      gap: var(--uui-size-space-4);
      flex-wrap: wrap;
    }

    .run-meta {
      display: flex;
      flex-direction: column;
      gap: 6px;
      flex: 1;
      min-width: 280px;
    }

    .run-title-line {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
      flex-wrap: wrap;
    }

    .run-sub-line {
      display: flex;
      gap: var(--uui-size-space-3);
      flex-wrap: wrap;
      font-size: var(--uui-type-small-size);
      color: var(--uui-color-text-alt);
    }

    .stage-line {
      font-size: var(--uui-type-small-size);
      color: var(--uui-color-text);
    }

    .run-card-actions {
      display: flex;
      gap: var(--uui-size-space-2);
      flex-wrap: wrap;
      align-items: center;
    }

    .run-details {
      padding: var(--uui-size-space-4);
      border-top: 1px solid var(--uui-color-border);
      background: var(--uui-color-surface-alt);
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-3);
    }

    .summary-chips {
      display: flex;
      gap: var(--uui-size-space-2);
      flex-wrap: wrap;
    }

    .chip {
      padding: 3px 10px;
      border-radius: 12px;
      background: var(--uui-color-surface);
      border: 1px solid var(--uui-color-border);
      font-size: var(--uui-type-small-size);
    }

    .issues-toolbar {
      display: flex;
      justify-content: space-between;
      align-items: center;
      gap: var(--uui-size-space-2);
    }

    .issue-table-wrap {
      overflow-x: auto;
    }

    .clean-table {
      width: 100%;
      border-collapse: collapse;
      font-size: var(--uui-type-small-size);
      background: var(--uui-color-surface);
    }

    .clean-table th,
    .clean-table td {
      padding: 8px 10px;
      text-align: left;
      border-bottom: 1px solid var(--uui-color-border);
    }

    .clean-table th {
      font-weight: 600;
      background: var(--uui-color-surface-alt);
    }

    .status-badge {
      display: inline-block;
      padding: 2px 9px;
      border-radius: 12px;
      font-size: 12px;
      font-weight: 600;
    }

    .status-positive {
      background: var(--uui-color-positive);
      color: #ffffff;
    }

    .status-warning {
      background: #8a6500;
      color: #ffffff;
    }

    .status-danger {
      background: var(--uui-color-danger);
      color: #ffffff;
    }

    .status-info {
      background: var(--uui-color-interactive);
      color: #ffffff;
    }

    .status-default {
      background: var(--uui-color-surface-emphasis);
      color: var(--uui-color-text);
    }

    .warn-pill {
      padding: 1px 8px;
      border-radius: 10px;
      background: #8a6500;
      color: #ffffff;
      font-weight: 600;
    }

    .err-pill {
      padding: 1px 8px;
      border-radius: 10px;
      background: var(--uui-color-danger);
      color: #ffffff;
      font-weight: 600;
    }

    .muted {
      color: var(--uui-color-text-alt);
      font-size: var(--uui-type-small-size);
    }

    .pager {
      display: flex;
      align-items: center;
      justify-content: center;
      gap: var(--uui-size-space-3);
      margin-top: var(--uui-size-space-4);
    }
  `;
}

export default MerchelloDataSyncHistoryViewElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-data-sync-history-view": MerchelloDataSyncHistoryViewElement;
  }
}
