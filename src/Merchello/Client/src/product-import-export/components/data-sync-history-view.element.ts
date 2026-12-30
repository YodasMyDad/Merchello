import { LitElement, css, html, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import { MerchelloApi } from "@api/merchello-api.js";
import { merchelloTableStyles } from "@shared/styles/table.styles.js";
import { formatDateTime, formatNumber } from "@shared/utils/formatting.js";
import { MERCHELLO_DATA_SYNC_STUDIO_CONTEXT } from "@product-import-export/contexts/product-import-export-workspace.context.js";
import {
  DataSyncDirection,
  DataSyncEntityType,
  DataSyncIssueSeverity,
  type DataSyncIssueDto,
  type DataSyncRunDto,
} from "@product-import-export/types/data-sync.types.js";
import {
  canCancelDataSyncRun,
  canRevertDataSyncEntity,
  getEntityLabel,
  triggerBlobDownload,
} from "@product-import-export/utils/data-sync-helpers.js";
import { MerchelloPermissionsController } from "@permissions/controllers/permissions.controller.js";
import { MERCHELLO_STORE_CHANGED_EVENT } from "@stores/services/active-store.store.js";
import { localizeStatusLabel, localizeTerm } from "@localization/utils/localize.js";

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
  @state() private _issuesPage = 1;
  @state() private _issuesTotalItems = 0;
  @state() private _issuesHasNextPage = false;
  @state() private _isLoadingIssues = false;
  @state() private _isLoadingMoreIssues = false;
  @state() private _issuesErrorMessage: string | null = null;
  @state() private _severityFilter = "all";
  @state() private _busyRunId: string | null = null;
  @state() private _confirmRevertRunId: string | null = null;

  #notificationContext?: UmbNotificationContext;
  #permissions = new MerchelloPermissionsController(this);
  #isConnected = false;
  #loadGeneration = 0;

  #handleStoreChanged = (): void => {
    if (!this.#isConnected) return;
    this.#loadGeneration++;
    this._page = 1;
    this._runs = [];
    this._expandedRunId = null;
    this._issues = [];
    this._issuesPage = 1;
    this._issuesTotalItems = 0;
    this._issuesHasNextPage = false;
    this._isLoadingIssues = false;
    this._isLoadingMoreIssues = false;
    this._issuesErrorMessage = null;
    this._confirmRevertRunId = null;
    this._busyRunId = null;
    this._errorMessage = null;
    void this._loadRuns();
  };

  private _canCancel(run: DataSyncRunDto): boolean {
    return run.canCancel && canCancelDataSyncRun(this.#permissions, run.entityType, run.direction);
  }

  private _canRevert(run: DataSyncRunDto): boolean {
    return run.canRevert && canRevertDataSyncEntity(this.#permissions, run.entityType);
  }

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
    window.addEventListener(MERCHELLO_STORE_CHANGED_EVENT, this.#handleStoreChanged);
    this._loadRuns();
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    this.#isConnected = false;
    window.removeEventListener(MERCHELLO_STORE_CHANGED_EVENT, this.#handleStoreChanged);
  }

  private async _loadRuns(): Promise<void> {
    const generation = ++this.#loadGeneration;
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

    if (!this.#isConnected || generation !== this.#loadGeneration) return;
    this._isLoading = false;

    if (error || !data) {
      this._errorMessage = error?.message ?? localizeTerm(this, "merchelloImportExport_failedToLoadHistory", "Failed to load run history.");
      return;
    }

    this._runs = data.items ?? [];
    this._totalPages = data.totalPages ?? 1;
  }

  private async _toggleExpand(runId: string): Promise<void> {
    if (this._expandedRunId === runId) {
      this._expandedRunId = null;
      this._issues = [];
      this._issuesPage = 1;
      this._issuesTotalItems = 0;
      this._issuesHasNextPage = false;
      this._issuesErrorMessage = null;
      return;
    }

    this._expandedRunId = runId;
    this._severityFilter = "all";
    await this._loadIssues(runId, false);
  }

  private async _loadIssues(runId: string, append = false): Promise<void> {
    const generation = this.#loadGeneration;
    const targetPage = append ? this._issuesPage + 1 : 1;

    if (append) {
      this._isLoadingMoreIssues = true;
    } else {
      this._isLoadingIssues = true;
      this._issues = [];
      this._issuesPage = 1;
      this._issuesTotalItems = 0;
      this._issuesHasNextPage = false;
    }
    this._issuesErrorMessage = null;

    const severity =
      this._severityFilter === "all" ? undefined : (Number(this._severityFilter) as DataSyncIssueSeverity);
    const { data, error } = await MerchelloApi.getDataSyncRunIssues(runId, {
      severity,
      page: targetPage,
      pageSize: 100,
    });
    if (!this.#isConnected || generation !== this.#loadGeneration || this._expandedRunId !== runId) return;

    this._isLoadingIssues = false;
    this._isLoadingMoreIssues = false;

    if (error || !data) {
      this._issuesErrorMessage =
        error?.message ?? localizeTerm(this, "merchelloImportExport_failedToLoadRunIssues", "Failed to load run issues.");
      return;
    }

    const loadedItems = data.items ?? [];
    this._issues = append ? [...this._issues, ...loadedItems] : loadedItems;
    this._issuesPage = targetPage;
    this._issuesTotalItems = data.totalItems ?? this._issues.length;
    this._issuesHasNextPage = Boolean(data.hasNextPage) || this._issues.length < this._issuesTotalItems;
  }

  private async _downloadArtifact(run: DataSyncRunDto, kind: "export" | "errors" | "redirects"): Promise<void> {
    const { blob, fileName, error } = await MerchelloApi.downloadDataSyncArtifact(run.id, kind);
    if (!this.#isConnected) return;
    if (error || !blob) {
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(this, "merchelloImportExport_downloadFailedHeadline", "Download failed"),
          message: error?.message ?? localizeTerm(this, "merchelloImportExport_artifactUnavailable", "Artifact unavailable."),
        },
      });
      return;
    }

    triggerBlobDownload(blob, fileName ?? `merchello-${kind}-${run.id}.csv`);
  }

  private async _cancelRun(runId: string): Promise<void> {
    const run = this._runs.find((r) => r.id === runId);
    if (run && !this._canCancel(run)) {
      return;
    }

    this._busyRunId = runId;
    const { error } = await MerchelloApi.cancelDataSyncRun(runId);
    if (!this.#isConnected) return;
    this._busyRunId = null;
    if (error) {
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(this, "merchelloImportExport_cancelFailedHeadline", "Cancel failed"),
          message: error.message,
        },
      });
      return;
    }

    await this._loadRuns();
  }

  private async _confirmAndRevertRun(runId: string): Promise<void> {
    const run = this._runs.find((r) => r.id === runId);
    if (run && !this._canRevert(run)) {
      return;
    }

    this._busyRunId = runId;
    this._confirmRevertRunId = null;
    const { data, error } = await MerchelloApi.revertDataSyncRun(runId);
    if (!this.#isConnected) return;
    this._busyRunId = null;

    if (error || !data) {
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(this, "merchelloImportExport_revertFailedHeadline", "Revert failed"),
          message: error?.message ?? localizeTerm(this, "merchelloImportExport_unableToRevertRun", "Unable to revert run."),
        },
      });
      return;
    }

    this.#notificationContext?.peek("positive", {
      data: {
        headline: localizeTerm(this, "merchelloImportExport_runRevertedHeadline", "Run reverted"),
        message: data.stageMessage ?? localizeTerm(this, "merchelloImportExport_runRevertedShortMessage", "Imported records were reverted."),
      },
    });
    await this._loadRuns();
  }

  private _formatDate(iso: string | null): string {
    if (!iso) return "—";
    return formatDateTime(iso);
  }

  override render() {
    return html`
      <div class="history-page">
        <uui-box headline=${localizeTerm(this, "merchelloImportExport_historyHeadline", "Import & Export Run History")}>
          <div class="filters-bar">
            <uui-select
              label=${localizeTerm(this, "merchelloImportExport_filterByEntityAria", "Filter by entity type")}
              .options=${[
                { name: localizeTerm(this, "merchelloImportExport_allEntities", "All Entities"), value: "all", selected: this._entityFilter === "all" },
                { name: localizeTerm(this, "merchello_products", "Products"), value: String(DataSyncEntityType.Products), selected: this._entityFilter === String(DataSyncEntityType.Products) },
                { name: localizeTerm(this, "merchelloImportExport_entityInventory", "Inventory"), value: String(DataSyncEntityType.Inventory), selected: this._entityFilter === String(DataSyncEntityType.Inventory) },
                { name: localizeTerm(this, "merchello_customers", "Customers"), value: String(DataSyncEntityType.Customers), selected: this._entityFilter === String(DataSyncEntityType.Customers) },
                { name: localizeTerm(this, "merchello_orders", "Orders"), value: String(DataSyncEntityType.Orders), selected: this._entityFilter === String(DataSyncEntityType.Orders) },
                { name: localizeTerm(this, "merchelloImportExport_entityShipping", "Shipping"), value: String(DataSyncEntityType.Shipping), selected: this._entityFilter === String(DataSyncEntityType.Shipping) },
                { name: localizeTerm(this, "merchello_reviews", "Reviews"), value: String(DataSyncEntityType.Reviews), selected: this._entityFilter === String(DataSyncEntityType.Reviews) },
              ]}
              @change=${(e: Event) => {
                this._entityFilter = (e.target as HTMLSelectElement).value;
                this._page = 1;
                this._loadRuns();
              }}>
            </uui-select>

            <uui-select
              label=${localizeTerm(this, "merchelloImportExport_filterByDirectionAria", "Filter by direction")}
              .options=${[
                { name: localizeTerm(this, "merchelloImportExport_directionAll", "Imports & Exports"), value: "all", selected: this._directionFilter === "all" },
                { name: localizeTerm(this, "merchelloImportExport_directionImportsOnly", "Imports only"), value: String(DataSyncDirection.Import), selected: this._directionFilter === String(DataSyncDirection.Import) },
                { name: localizeTerm(this, "merchelloImportExport_directionExportsOnly", "Exports only"), value: String(DataSyncDirection.Export), selected: this._directionFilter === String(DataSyncDirection.Export) },
              ]}
              @change=${(e: Event) => {
                this._directionFilter = (e.target as HTMLSelectElement).value;
                this._page = 1;
                this._loadRuns();
              }}>
            </uui-select>

            <uui-button
              label=${localizeTerm(this, "merchelloImportExport_refreshHistoryAria", "Refresh history")}
              look="secondary"
              @click=${this._loadRuns}>
              <uui-icon name="icon-refresh"></uui-icon>
              ${localizeTerm(this, "merchelloCommon_refresh", "Refresh")}
            </uui-button>
          </div>

          ${this._isLoading
            ? html`<div class="state-box">
                <uui-loader></uui-loader>
                <span>${localizeTerm(this, "merchelloImportExport_loadingHistory", "Loading run history...")}</span>
              </div>`
            : this._errorMessage
              ? html`<div class="alert-danger" role="alert">${this._errorMessage}</div>`
              : this._runs.length === 0
                ? html`<div class="state-box">
                    ${localizeTerm(this, "merchelloImportExport_noRunsYet", "No import or export runs recorded yet.")}
                  </div>`
                : html`
                    <div class="run-list">
                      ${this._runs.map((run) => this._renderRunCard(run))}
                    </div>

                    ${this._totalPages > 1
                      ? html`
                          <div class="pager">
                            <uui-button
                              label=${localizeTerm(this, "merchelloImportExport_previousPageAria", "Previous page")}
                              look="secondary"
                              ?disabled=${this._page <= 1}
                              @click=${() => {
                                this._page--;
                                this._loadRuns();
                              }}>
                              ${localizeTerm(this, "merchelloCommon_previous", "Previous")}
                            </uui-button>
                            <span>${localizeTerm(this, "merchelloCommon_pageOf", "Page %0% of %1%", this._page, this._totalPages)}</span>
                            <uui-button
                              label=${localizeTerm(this, "merchelloImportExport_nextPageAria", "Next page")}
                              look="secondary"
                              ?disabled=${this._page >= this._totalPages}
                              @click=${() => {
                                this._page++;
                                this._loadRuns();
                              }}>
                              ${localizeTerm(this, "merchelloCommon_next", "Next")}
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
    const directionText =
      run.direction === DataSyncDirection.Import
        ? localizeTerm(this, "merchelloCommon_import", "Import")
        : localizeTerm(this, "merchelloCommon_export", "Export");

    return html`
      <div class="run-card">
        <div class="run-card-header">
          <div class="run-meta">
            <div class="run-title-line">
              <span class="status-badge status-${run.statusCssClass}">
                ${localizeStatusLabel(this, run.statusLabel, run.statusCssClass)}
              </span>
              <strong>${directionText}: ${getEntityLabel(run.entityType)}</strong>
              <span class="muted">${run.inputFileName || run.outputFileName || run.sourceAdapterAlias}</span>
            </div>
            <div class="run-sub-line">
              <span>${localizeTerm(this, "merchelloImportExport_createdPrefix", "Created: %0%", this._formatDate(run.dateCreatedUtc))}</span>
              ${run.requestedByUserName
                ? html`<span>${localizeTerm(this, "merchelloImportExport_byUserPrefix", "By: %0%", run.requestedByUserName)}</span>`
                : nothing}
              <span>
                ${localizeTerm(
                  this,
                  "merchelloImportExport_processedSummary",
                  "Processed %0% / %1% (%2% created · %3% updated · %4% skipped)",
                  formatNumber(run.itemsProcessed, 0),
                  formatNumber(run.totalItems, 0),
                  formatNumber(run.itemsCreated, 0),
                  formatNumber(run.itemsUpdated, 0),
                  formatNumber(run.itemsSkipped, 0),
                )}
              </span>
              ${run.warningCount > 0
                ? html`<span class="warn-pill">
                    ${run.warningCount === 1
                      ? localizeTerm(this, "merchelloImportExport_warningCountSingular", "%0% warning", formatNumber(run.warningCount, 0))
                      : localizeTerm(this, "merchelloImportExport_warningCountPlural", "%0% warnings", formatNumber(run.warningCount, 0))}
                  </span>`
                : nothing}
              ${run.errorCount > 0
                ? html`<span class="err-pill">
                    ${run.errorCount === 1
                      ? localizeTerm(this, "merchelloImportExport_errorCountSingular", "%0% error", formatNumber(run.errorCount, 0))
                      : localizeTerm(this, "merchelloImportExport_errorCountPlural", "%0% errors", formatNumber(run.errorCount, 0))}
                  </span>`
                : nothing}
            </div>
            ${run.stageMessage ? html`<div class="stage-line">${run.stageMessage}</div>` : nothing}
          </div>

          <div class="run-card-actions">
            ${run.hasExportArtifact
              ? html`
                  <uui-button
                    label=${localizeTerm(this, "merchelloImportExport_downloadExportCsvAria", "Download export CSV")}
                    look="primary"
                    compact
                    @click=${() => this._downloadArtifact(run, "export")}>
                    ${localizeTerm(this, "merchelloImportExport_exportCsvButton", "Export CSV")}
                  </uui-button>
                `
              : nothing}
            ${run.hasRedirectMap
              ? html`
                  <uui-button
                    label=${localizeTerm(this, "merchelloImportExport_downloadRedirectsAria", "Download 301 redirect map CSV")}
                    look="secondary"
                    compact
                    @click=${() => this._downloadArtifact(run, "redirects")}>
                    ${localizeTerm(this, "merchelloImportExport_redirects301Button", "301 Redirects")}
                  </uui-button>
                `
              : nothing}
            ${run.hasErrorReport
              ? html`
                  <uui-button
                    label=${localizeTerm(this, "merchelloImportExport_downloadErrorCsvAria", "Download error report CSV")}
                    look="secondary"
                    compact
                    @click=${() => this._downloadArtifact(run, "errors")}>
                    ${localizeTerm(this, "merchelloImportExport_errorCsvButton", "Error CSV")}
                  </uui-button>
                `
              : nothing}
            ${this._canCancel(run)
              ? html`
                  <uui-button
                    label=${localizeTerm(this, "merchelloImportExport_cancelRunAria", "Cancel run")}
                    look="secondary"
                    color="danger"
                    compact
                    ?disabled=${isBusy}
                    @click=${() => this._cancelRun(run.id)}>
                    ${localizeTerm(this, "merchelloCommon_cancel", "Cancel")}
                  </uui-button>
                `
              : nothing}
            ${this._canRevert(run)
              ? this._confirmRevertRunId === run.id
                ? html`
                    <uui-button
                      label=${localizeTerm(this, "merchelloImportExport_confirmRevertRunAria", "Confirm revert run")}
                      look="primary"
                      color="danger"
                      compact
                      ?disabled=${isBusy}
                      @click=${() => this._confirmAndRevertRun(run.id)}>
                      ${localizeTerm(this, "merchelloImportExport_confirmRevert", "Confirm revert")}
                    </uui-button>
                    <uui-button
                      label=${localizeTerm(this, "merchelloImportExport_cancelRevertAria", "Cancel revert")}
                      look="secondary"
                      compact
                      @click=${() => {
                        this._confirmRevertRunId = null;
                      }}>
                      ${localizeTerm(this, "merchelloImportExport_keepButton", "Keep")}
                    </uui-button>
                  `
                : html`
                    <uui-button
                      label=${localizeTerm(this, "merchelloImportExport_revertImportedRunAria", "Revert imported run")}
                      look="outline"
                      color="danger"
                      compact
                      ?disabled=${isBusy}
                      @click=${() => {
                        this._confirmRevertRunId = run.id;
                      }}>
                      ${localizeTerm(this, "merchelloImportExport_revertRun", "Revert run")}
                    </uui-button>
                  `
              : nothing}
            <uui-button
              label=${isExpanded
                ? localizeTerm(this, "merchelloImportExport_hideRunDetailsAria", "Hide run details")
                : localizeTerm(this, "merchelloImportExport_inspectRunDetailsAria", "Inspect run details")}
              look="secondary"
              compact
              @click=${() => this._toggleExpand(run.id)}>
              ${isExpanded
                ? localizeTerm(this, "merchelloImportExport_hideDetails", "Hide details")
                : localizeTerm(this, "merchelloImportExport_detailsButton", "Details")}
            </uui-button>
          </div>
        </div>

        ${this._confirmRevertRunId === run.id && this._canRevert(run)
          ? html`<p class="revert-hint" role="status">${localizeTerm(
                this,
                "merchelloImportExport_revertScopeHint",
                "Reverting removes what this import created and puts stock levels back. Records that the import only updated keep their imported values, because their old values were not stored. Products and customers that were used since then, for example in an order, stay.",
              )}</p>`
          : nothing}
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
                  ? html`<span class="chip">
                      ${localizeTerm(
                        this,
                        "merchelloImportExport_chipHtmlImagesLocalised",
                        "HTML Images Localised: %0%",
                        formatNumber(run.summary.bodyHtmlImagesLocalizedCount, 0),
                      )}
                    </span>`
                  : nothing}
                ${run.summary.addressesSavedCount > 0
                  ? html`<span class="chip">
                      ${localizeTerm(
                        this,
                        "merchelloImportExport_chipAddressesSaved",
                        "Addresses Saved: %0%",
                        formatNumber(run.summary.addressesSavedCount, 0),
                      )}
                    </span>`
                  : nothing}
                ${run.summary.lineItemsLinkedBySkuCount > 0
                  ? html`<span class="chip">
                      ${localizeTerm(
                        this,
                        "merchelloImportExport_chipLinkedBySku",
                        "Linked by SKU: %0%",
                        formatNumber(run.summary.lineItemsLinkedBySkuCount, 0),
                      )}
                    </span>`
                  : nothing}
                ${run.summary.lineItemsLinkedByTitleCount > 0
                  ? html`<span class="chip">
                      ${localizeTerm(
                        this,
                        "merchelloImportExport_chipLinkedByTitle",
                        "Linked by Legacy Title: %0%",
                        formatNumber(run.summary.lineItemsLinkedByTitleCount, 0),
                      )}
                    </span>`
                  : nothing}
                ${run.summary.redirectEntriesCount > 0
                  ? html`<span class="chip">
                      ${localizeTerm(
                        this,
                        "merchelloImportExport_chipRedirects",
                        "301 Redirects: %0%",
                        formatNumber(run.summary.redirectEntriesCount, 0),
                      )}
                    </span>`
                  : nothing}
                ${run.summary.revertedRecordCount > 0
                  ? html`<span class="chip">
                      ${localizeTerm(
                        this,
                        "merchelloImportExport_chipRevertedRecords",
                        "Reverted Records: %0%",
                        formatNumber(run.summary.revertedRecordCount, 0),
                      )}
                    </span>`
                  : nothing}
              </div>
            `
          : nothing}

        <div class="issues-toolbar">
          <strong>${localizeTerm(this, "merchelloImportExport_issuesDiagnosticsHeading", "Issues & Diagnostics")}</strong>
          <select
            class="native-select"
            aria-label=${localizeTerm(this, "merchelloImportExport_filterIssuesSeverityAria", "Filter run issues by severity")}
            .value=${this._severityFilter}
            @change=${(e: Event) => {
              this._severityFilter = (e.target as HTMLSelectElement).value;
              this._loadIssues(run.id);
            }}>
            <option value="all">${localizeTerm(this, "merchelloImportExport_allSeverities", "All Severities")}</option>
            <option value=${DataSyncIssueSeverity.Error}>${localizeTerm(this, "merchelloImportExport_severityErrors", "Errors")}</option>
            <option value=${DataSyncIssueSeverity.Warning}>${localizeTerm(this, "merchelloImportExport_severityWarnings", "Warnings")}</option>
            <option value=${DataSyncIssueSeverity.Info}>${localizeTerm(this, "merchelloImportExport_severityInfo", "Info")}</option>
          </select>
        </div>

        ${this._isLoadingIssues
          ? html`<uui-loader></uui-loader>`
          : this._issuesErrorMessage
            ? html`<div class="alert-danger" role="alert">${this._issuesErrorMessage}</div>`
            : this._issues.length === 0
              ? html`<p class="muted">
                  ${localizeTerm(this, "merchelloImportExport_noIssuesLogged", "No issues logged for this run.")}
                </p>`
              : html`
                  <div class="table-container">
                    <uui-table class="merchello-table">
                      <uui-table-head>
                        <uui-table-head-cell>${localizeTerm(this, "merchelloImportExport_columnSeverity", "Severity")}</uui-table-head-cell>
                        <uui-table-head-cell>${localizeTerm(this, "merchelloImportExport_columnRow", "Row")}</uui-table-head-cell>
                        <uui-table-head-cell>${localizeTerm(this, "merchelloImportExport_columnRecord", "Record")}</uui-table-head-cell>
                        <uui-table-head-cell>${localizeTerm(this, "merchelloImportExport_columnField", "Field")}</uui-table-head-cell>
                        <uui-table-head-cell>${localizeTerm(this, "merchelloImportExport_columnMessage", "Message")}</uui-table-head-cell>
                      </uui-table-head>
                      ${this._issues.map(
                        (issue) => html`
                          <uui-table-row>
                            <uui-table-cell>
                              <span class="status-badge status-${issue.severityCssClass}">
                                ${localizeStatusLabel(this, issue.severityLabel, issue.severityCssClass)}
                              </span>
                            </uui-table-cell>
                            <uui-table-cell>${issue.rowNumber ?? "—"}</uui-table-cell>
                            <uui-table-cell>${issue.entityKey ?? "—"}</uui-table-cell>
                            <uui-table-cell>${issue.field ?? "—"}</uui-table-cell>
                            <uui-table-cell>${issue.message}</uui-table-cell>
                          </uui-table-row>
                        `
                      )}
                    </uui-table>
                  </div>
                  ${this._issuesHasNextPage || this._issuesTotalItems > this._issues.length || this._issues.length >= 100
                    ? html`
                        <div class="issues-truncation-bar">
                          <span class="muted">
                            ${this._issuesTotalItems > this._issues.length
                              ? localizeTerm(
                                  this,
                                  "merchelloImportExport_issuesShowingOfTotal",
                                  "Showing %0% of %1% issues.",
                                  formatNumber(this._issues.length, 0),
                                  formatNumber(this._issuesTotalItems, 0),
                                )
                              : localizeTerm(
                                  this,
                                  "merchelloImportExport_issuesShowingCount",
                                  "Showing %0% issues.",
                                  formatNumber(this._issues.length, 0),
                                )}
                            ${run.hasErrorReport && (this._issuesHasNextPage || this._issues.length >= 100)
                              ? html` ${localizeTerm(
                                  this,
                                  "merchelloImportExport_downloadFullErrorCsvHint",
                                  "Download Error CSV for the complete list.",
                                )}`
                              : nothing}
                          </span>
                          ${this._issuesHasNextPage
                            ? html`
                                <uui-button
                                  label=${localizeTerm(this, "merchelloImportExport_loadMoreIssuesAria", "Load more run issues")}
                                  look="secondary"
                                  compact
                                  ?disabled=${this._isLoadingMoreIssues}
                                  @click=${() => this._loadIssues(run.id, true)}>
                                  ${this._isLoadingMoreIssues
                                    ? localizeTerm(this, "merchelloCommon_loading", "Loading...")
                                    : localizeTerm(this, "merchelloImportExport_loadMoreIssuesButton", "Load more issues")}
                                </uui-button>
                              `
                            : nothing}
                        </div>
                      `
                    : nothing}
                `}
      </div>
    `;
  }

  static override readonly styles = [
    merchelloTableStyles,
    css`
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

    .revert-hint {
      margin: 0;
      padding: 0 var(--uui-size-space-4) var(--uui-size-space-4);
      color: var(--uui-color-text);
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

    .issues-truncation-bar {
      display: flex;
      align-items: center;
      justify-content: space-between;
      gap: var(--uui-size-space-3);
      flex-wrap: wrap;
      padding-top: var(--uui-size-space-2);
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
      background: var(--merchello-color-warning-status-background, #8a6500);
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
      background: var(--merchello-color-warning-status-background, #8a6500);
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
  `,
  ];
}

export default MerchelloDataSyncHistoryViewElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-data-sync-history-view": MerchelloDataSyncHistoryViewElement;
  }
}
