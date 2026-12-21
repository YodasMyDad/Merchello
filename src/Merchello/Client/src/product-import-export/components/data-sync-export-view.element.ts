import { LitElement, css, html, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import { MerchelloApi } from "@api/merchello-api.js";
import {
  MERCHELLO_DATA_SYNC_STUDIO_CONTEXT,
  type MerchelloProductImportExportWorkspaceContext,
} from "@product-import-export/contexts/product-import-export-workspace.context.js";
import {
  DataSyncEntityType,
  DataSyncRunStatus,
  type DataSyncRunDto,
} from "@product-import-export/types/data-sync.types.js";
import {
  canExportDataSyncEntity,
  getEntityLabel,
  getFirstPermittedExportEntity,
  triggerBlobDownload,
} from "@product-import-export/utils/data-sync-helpers.js";
import { MerchelloPermissionsController } from "@permissions/controllers/permissions.controller.js";
import { MERCHELLO_STORE_CHANGED_EVENT } from "@stores/services/active-store.store.js";
import { localizeStatusLabel, localizeTerm } from "@localization/utils/localize.js";

/** Consecutive failed status polls tolerated before polling gives up (transient 5xx / network blips). */
const MAX_CONSECUTIVE_POLL_FAILURES = 5;

@customElement("merchello-data-sync-export-view")
export class MerchelloDataSyncExportViewElement extends UmbElementMixin(LitElement) {
  @state() private _selectedEntity: DataSyncEntityType = DataSyncEntityType.Products;
  @state() private _formatAlias = "shopify-csv";
  @state() private _isStarting = false;
  @state() private _activeExportRun: DataSyncRunDto | null = null;
  @state() private _errorMessage: string | null = null;

  #studioContext?: MerchelloProductImportExportWorkspaceContext;
  #notificationContext?: UmbNotificationContext;
  #permissions = new MerchelloPermissionsController(this);
  #pollTimer?: ReturnType<typeof setInterval>;
  #pollRunId?: string;
  #pollFailureCount = 0;
  #isConnected = false;
  #loadGeneration = 0;
  #userSelectedEntity = false;

  #handleStoreChanged = (): void => {
    if (!this.#isConnected) return;
    this.#loadGeneration++;
    this._stopPolling();
    this._activeExportRun = null;
    this._isStarting = false;
    this._errorMessage = null;
  };

  private _canExport(entityType: DataSyncEntityType): boolean {
    return canExportDataSyncEntity(this.#permissions, entityType);
  }

  constructor() {
    super();
    this.consumeContext(MERCHELLO_DATA_SYNC_STUDIO_CONTEXT, (ctx) => {
      this.#studioContext = ctx;
      if (ctx) {
        this.observe(ctx.liveProgress, (update) => {
          if (!update || !this._activeExportRun || update.runId !== this._activeExportRun.id) return;
          if (
            update.status === DataSyncRunStatus.Completed ||
            update.status === DataSyncRunStatus.CompletedWithErrors ||
            update.status === DataSyncRunStatus.Failed
          ) {
            this._refreshExportRun(update.runId);
          }
        });
      }
    });
    this.consumeContext(UMB_NOTIFICATION_CONTEXT, (ctx) => {
      this.#notificationContext = ctx;
    });
  }

  override connectedCallback(): void {
    super.connectedCallback();
    this.#isConnected = true;
    this._ensurePermittedEntity();
    window.addEventListener(MERCHELLO_STORE_CHANGED_EVENT, this.#handleStoreChanged);
  }

  protected override willUpdate(changedProperties: Map<PropertyKey, unknown>): void {
    super.willUpdate(changedProperties);
    this._ensurePermittedEntity();
  }

  private _ensurePermittedEntity(): void {
    if (this.#userSelectedEntity || this._canExport(this._selectedEntity)) {
      return;
    }
    const firstPermitted = getFirstPermittedExportEntity(this.#permissions);
    if (firstPermitted !== null) {
      this._selectedEntity = firstPermitted;
    }
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    this.#isConnected = false;
    window.removeEventListener(MERCHELLO_STORE_CHANGED_EVENT, this.#handleStoreChanged);
    this._stopPolling();
  }

  private _stopPolling(): void {
    if (this.#pollTimer) {
      clearInterval(this.#pollTimer);
      this.#pollTimer = undefined;
    }
    this.#pollRunId = undefined;
  }

  private async _startExport(): Promise<void> {
    if (!this._canExport(this._selectedEntity)) {
      return;
    }

    const generation = this.#loadGeneration;
    this._isStarting = true;
    this._errorMessage = null;

    const { data, error } = await MerchelloApi.startDataSyncExport({
      entityType: this._selectedEntity,
      sourceAdapterAlias:
        this._selectedEntity === DataSyncEntityType.Reviews
          ? "reviews-csv"
          : this._formatAlias,
    });

    if (!this.#isConnected || generation !== this.#loadGeneration) return;
    this._isStarting = false;

    if (error || !data) {
      this._errorMessage = error?.message ?? localizeTerm(this, "merchelloImportExport_failedToQueueExport", "Failed to queue export run.");
      return;
    }

    this._activeExportRun = data;
    this.#studioContext?.setActiveRun(data);
    this._startPolling(data.id);
  }

  private _startPolling(runId: string): void {
    this._stopPolling();
    this.#pollFailureCount = 0;
    this.#pollRunId = runId;
    this.#pollTimer = setInterval(() => {
      void this._refreshExportRun(runId);
    }, 1500);
  }

  private async _refreshExportRun(runId: string): Promise<void> {
    const generation = this.#loadGeneration;
    const { data, error, statusCode } = await MerchelloApi.getDataSyncRun(runId);
    // Disconnecting and store switches stop polling themselves.
    if (!this.#isConnected || generation !== this.#loadGeneration) return;

    if (this._activeExportRun?.id !== runId) {
      // Stale response for a run that is no longer active. Stop only a timer that is still polling that
      // run; a newer run's timer must keep going.
      if (this.#pollRunId === runId) {
        this._stopPolling();
      }
      return;
    }

    if (error || !data) {
      // Keep polling through transient failures; give up only when the run is definitively unreachable
      // (403/404) or the failures persist.
      this.#pollFailureCount++;
      if (statusCode === 403 || statusCode === 404 || this.#pollFailureCount >= MAX_CONSECUTIVE_POLL_FAILURES) {
        this._stopPolling();
        this._errorMessage =
          error?.message ??
          localizeTerm(this, "merchelloImportExport_unableToLoadRunHistory", "Unable to load run history.");
      }
      return;
    }

    this.#pollFailureCount = 0;
    this._activeExportRun = data;
    if (data.status !== DataSyncRunStatus.Queued && data.status !== DataSyncRunStatus.Running) {
      this._stopPolling();
    }
  }

  private async _downloadExport(run: DataSyncRunDto): Promise<void> {
    const { blob, fileName, error } = await MerchelloApi.downloadDataSyncArtifact(run.id, "export");
    if (!this.#isConnected) return;

    if (error || !blob) {
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(this, "merchelloImportExport_downloadFailedHeadline", "Download failed"),
          message: error?.message ?? localizeTerm(this, "merchelloImportExport_unableToDownloadExportCsv", "Unable to download export CSV."),
        },
      });
      return;
    }

    triggerBlobDownload(blob, fileName ?? `merchello-${run.entityTypeLabel.toLowerCase()}-export.csv`);
  }

  override render() {
    const entityOptions: Array<{ value: DataSyncEntityType; label: string; desc: string; icon: string }> = [
      {
        value: DataSyncEntityType.Products,
        label: localizeTerm(this, "merchello_products", "Products"),
        desc: localizeTerm(
          this,
          "merchelloImportExport_exportProductsDesc",
          "All products, variants, prices, SKUs, barcodes, SEO, and media URLs.",
        ),
        icon: "icon-box",
      },
      {
        value: DataSyncEntityType.Inventory,
        label: localizeTerm(this, "merchelloImportExport_entityInventory", "Inventory"),
        desc: localizeTerm(
          this,
          "merchelloImportExport_exportInventoryDesc",
          "Per-warehouse stock, available quantities, committed stock, and HS codes.",
        ),
        icon: "icon-store",
      },
      {
        value: DataSyncEntityType.Customers,
        label: localizeTerm(this, "merchello_customers", "Customers"),
        desc: localizeTerm(
          this,
          "merchelloImportExport_exportCustomersDesc",
          "Customer profiles, tags, notes, tax-exempt status, and default addresses.",
        ),
        icon: "icon-users",
      },
      {
        value: DataSyncEntityType.Orders,
        label: localizeTerm(this, "merchello_orders", "Orders"),
        desc: localizeTerm(
          this,
          "merchelloImportExport_exportOrdersDesc",
          "Invoices, line items, payments, refunds, shipping methods, and tracking numbers.",
        ),
        icon: "icon-receipt-dollar",
      },
      {
        value: DataSyncEntityType.Shipping,
        label: localizeTerm(this, "merchelloImportExport_entityShipping", "Shipping"),
        desc: localizeTerm(
          this,
          "merchelloImportExport_exportShippingDesc",
          "Shipping options, country/state rates, price/weight/quantity tiers, and exclusions.",
        ),
        icon: "icon-truck",
      },
      {
        value: DataSyncEntityType.Reviews,
        label: localizeTerm(this, "merchello_reviews", "Reviews"),
        desc: localizeTerm(
          this,
          "merchelloImportExport_exportReviewsDesc",
          "Product reviews, star ratings, verified-buyer badges, merchant replies, and photo URLs.",
        ),
        icon: "icon-rate",
      },
    ];

    const run = this._activeExportRun;

    return html`
      <div class="export-page">
        <uui-box headline=${localizeTerm(this, "merchelloImportExport_exportHeadline", "Export Store Data to CSV")}>
          <p class="intro">
            ${localizeTerm(
              this,
              "merchelloImportExport_exportIntro",
              "All exports are UTF-8 (with BOM) and automatically protected against CSV formula injection so they open safely in Excel and Google Sheets.",
            )}
          </p>

          <div class="entity-grid">
            ${entityOptions.map((opt) => {
              const canExport = this._canExport(opt.value);
              const isSelected = this._selectedEntity === opt.value && canExport;
              return html`
                <button
                  type="button"
                  class="entity-card ${isSelected ? "selected" : ""} ${!canExport ? "locked" : ""}"
                  ?disabled=${!canExport}
                  title=${!canExport
                    ? localizeTerm(
                        this,
                        "merchelloImportExport_exportPermissionRequiredTooltip",
                        "You do not have permission to export %0%.",
                        opt.label,
                      )
                    : ""}
                  @click=${() => {
                    if (!canExport) return;
                    this.#userSelectedEntity = true;
                    this._selectedEntity = opt.value;
                  }}>
                  <div class="entity-card-head">
                    <uui-icon name=${canExport ? opt.icon : "icon-lock"}></uui-icon>
                    <strong>${opt.label}</strong>
                    ${!canExport
                      ? html`<uui-tag look="secondary" class="locked-tag">
                          ${localizeTerm(this, "merchelloImportExport_noPermissionBadge", "No permission")}
                        </uui-tag>`
                      : nothing}
                  </div>
                  <span>${opt.desc}</span>
                </button>
              `;
            })}
          </div>

          ${this._selectedEntity === DataSyncEntityType.Products
            ? html`
                <div class="format-row">
                  <uui-label for="export-format">
                    ${localizeTerm(this, "merchelloImportExport_productCsvFormatLabel", "Product CSV format")}
                  </uui-label>
                  <uui-select
                    id="export-format"
                    label=${localizeTerm(this, "merchelloImportExport_productExportCsvFormatAria", "Product export CSV format")}
                    .options=${[
                      {
                        name: localizeTerm(this, "merchelloImportExport_formatShopifyCompatible", "Shopify Compatible CSV"),
                        value: "shopify-csv",
                        selected: this._formatAlias === "shopify-csv",
                      },
                      {
                        name: localizeTerm(
                          this,
                          "merchelloImportExport_formatMerchelloExtended",
                          "Merchello Extended CSV (includes add-ons & extended data)",
                        ),
                        value: "merchello-extended-csv",
                        selected: this._formatAlias === "merchello-extended-csv",
                      },
                    ]}
                    @change=${(e: Event) => {
                      this._formatAlias = (e.target as HTMLSelectElement).value;
                    }}>
                  </uui-select>
                </div>
              `
            : nothing}

          ${this._errorMessage
            ? html`<div class="alert-danger" role="alert">${this._errorMessage}</div>`
            : nothing}

          <div class="actions">
            <uui-button
              label=${localizeTerm(this, "merchelloImportExport_startCsvExportAria", "Start CSV export")}
              look="primary"
              color="positive"
              ?disabled=${this._isStarting || !this._canExport(this._selectedEntity)}
              @click=${this._startExport}>
              <uui-icon name="icon-page-down"></uui-icon>
              ${this._isStarting
                ? localizeTerm(this, "merchelloImportExport_queuingExport", "Queuing export...")
                : localizeTerm(this, "merchelloImportExport_exportEntityCsv", "Export %0% CSV", getEntityLabel(this._selectedEntity))}
            </uui-button>
            <uui-button
              label=${localizeTerm(this, "merchelloImportExport_viewAllRunHistoryAria", "View all run history")}
              look="secondary"
              @click=${() => this.#studioContext?.navigateToView("history")}>
              ${localizeTerm(this, "merchelloImportExport_viewRunHistory", "View run history")}
            </uui-button>
          </div>
        </uui-box>

        ${run
          ? html`
              <uui-box headline=${localizeTerm(this, "merchelloImportExport_latestExportRunHeadline", "Latest Export Run")}>
                <div class="run-status-row">
                  <div>
                    <strong>
                      ${localizeTerm(this, "merchelloImportExport_entityExportTitle", "%0% Export", getEntityLabel(run.entityType))}
                    </strong>
                    <p class="run-msg">${run.stageMessage || localizeStatusLabel(this, run.statusLabel, run.statusCssClass)}</p>
                  </div>
                  <div class="run-actions">
                    <span class="status-badge status-${run.statusCssClass}">
                      ${localizeStatusLabel(this, run.statusLabel, run.statusCssClass)}
                    </span>
                    ${run.hasExportArtifact
                      ? html`
                          <uui-button
                            label=${localizeTerm(this, "merchelloImportExport_downloadExportedCsvAria", "Download exported CSV")}
                            look="primary"
                            color="positive"
                            @click=${() => this._downloadExport(run)}>
                            <uui-icon name="icon-download-alt"></uui-icon>
                            ${localizeTerm(this, "merchelloImportExport_downloadCsv", "Download CSV")}
                          </uui-button>
                        `
                      : run.status === DataSyncRunStatus.Queued || run.status === DataSyncRunStatus.Running
                        ? html`<uui-loader></uui-loader>`
                        : nothing}
                  </div>
                </div>
              </uui-box>
            `
          : nothing}
      </div>
    `;
  }

  static override readonly styles = css`
    :host {
      display: block;
    }

    .export-page {
      padding: var(--uui-size-layout-1);
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-5);
      max-width: 1120px;
    }

    .intro {
      margin: 0 0 var(--uui-size-space-4) 0;
      color: var(--uui-color-text-alt);
    }

    .entity-grid {
      display: grid;
      grid-template-columns: repeat(auto-fit, minmax(220px, 1fr));
      gap: var(--uui-size-space-3);
      margin-bottom: var(--uui-size-space-4);
    }

    .entity-card {
      text-align: start;
      padding: var(--uui-size-space-4);
      border: 1px solid var(--uui-color-border);
      border-radius: var(--uui-border-radius);
      background: var(--uui-color-surface-alt);
      color: var(--uui-color-text);
      cursor: pointer;
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-2);
      font: inherit;
    }

    .entity-card.selected {
      border-color: var(--uui-color-positive);
      box-shadow: inset 0 0 0 1px var(--uui-color-positive);
      background: var(--uui-color-surface);
    }

    .entity-card.locked {
      opacity: 0.6;
      cursor: not-allowed;
      border-style: dashed;
    }

    .entity-card-head {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
    }

    .locked-tag {
      margin-inline-start: auto;
    }

    .entity-card span {
      font-size: var(--uui-type-small-size);
      color: var(--uui-color-text-alt);
      line-height: 1.4;
    }

    .format-row {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-1);
      max-width: 440px;
      margin-bottom: var(--uui-size-space-4);
    }

    .native-select {
      padding: 8px 10px;
      border: 1px solid var(--uui-color-border-standalone);
      border-radius: var(--uui-border-radius);
      background: var(--uui-color-surface);
      color: var(--uui-color-text);
      font: inherit;
    }

    .actions {
      display: flex;
      gap: var(--uui-size-space-2);
      flex-wrap: wrap;
    }

    .alert-danger {
      padding: var(--uui-size-space-3);
      margin-bottom: var(--uui-size-space-3);
      border-radius: var(--uui-border-radius);
      background: var(--uui-color-danger-standalone);
      color: var(--uui-color-danger-contrast);
      font-size: var(--uui-type-small-size);
    }

    .run-status-row {
      display: flex;
      align-items: center;
      justify-content: space-between;
      gap: var(--uui-size-space-4);
      flex-wrap: wrap;
    }

    .run-msg {
      margin: 4px 0 0 0;
      font-size: var(--uui-type-small-size);
      color: var(--uui-color-text-alt);
    }

    .run-actions {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-3);
    }

    .status-badge {
      display: inline-block;
      padding: 2px 10px;
      border-radius: 12px;
      font-size: var(--uui-type-small-size);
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
  `;
}

export default MerchelloDataSyncExportViewElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-data-sync-export-view": MerchelloDataSyncExportViewElement;
  }
}
