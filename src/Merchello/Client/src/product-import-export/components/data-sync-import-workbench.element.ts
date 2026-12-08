import { LitElement, css, html, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, query, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import { MerchelloApi } from "@api/merchello-api.js";
import { formatCurrency, formatNumber } from "@shared/utils/formatting.js";
import type { TaxGroupDto } from "@tax/types/tax.types.js";
import type { WarehouseListDto } from "@warehouses/types/warehouses.types.js";
import {
  MERCHELLO_DATA_SYNC_STUDIO_CONTEXT,
  type MerchelloProductImportExportWorkspaceContext,
} from "@product-import-export/contexts/product-import-export-workspace.context.js";
import {
  DataSyncEntityType,
  DataSyncInventoryStockSource,
  DataSyncMissingEmailPolicy,
  DataSyncPaymentReconciliationMode,
  DataSyncRunStatus,
  DataSyncTaxPriceMode,
  DataSyncUpdateMode,
  DataSyncUrlMode,
  type DataSyncCellOverrideDto,
  type DataSyncColumnMappingDto,
  type DataSyncGridPageDto,
  type DataSyncImportOptionsDto,
  type DataSyncMappingPresetDto,
  type DataSyncRunDto,
  type DataSyncSessionDto,
} from "@product-import-export/types/data-sync.types.js";
import {
  computeMappingStats,
  formatFileSize,
  getEntityLabel,
  getNextMigrationEntity,
  triggerBlobDownload,
} from "@product-import-export/utils/data-sync-helpers.js";

type WorkbenchStep = 1 | 2 | 3 | 4 | 5;

@customElement("merchello-data-sync-import-workbench")
export class MerchelloDataSyncImportWorkbenchElement extends UmbElementMixin(LitElement) {
  @state() private _step: WorkbenchStep = 1;
  @state() private _entityType: DataSyncEntityType = DataSyncEntityType.Products;
  @state() private _adapterAlias = "";
  @state() private _isDragOver = false;

  @state() private _session: DataSyncSessionDto | null = null;
  @state() private _activeRun: DataSyncRunDto | null = null;
  @state() private _presets: DataSyncMappingPresetDto[] = [];
  @state() private _warehouses: WarehouseListDto[] = [];
  @state() private _taxGroups: TaxGroupDto[] = [];

  @state() private _gridPage: DataSyncGridPageDto | null = null;
  @state() private _gridFilter: "all" | "errors" | "warnings" | "valid" = "all";
  @state() private _gridSearch = "";
  @state() private _gridPageNum = 1;
  @state() private _isLoadingGrid = false;
  @state() private _pendingCellEdits: Map<string, DataSyncCellOverrideDto> = new Map();

  @state() private _presetName = "";
  @state() private _isUploading = false;
  @state() private _isUpdatingSession = false;
  @state() private _isCommitting = false;
  @state() private _isReverting = false;
  @state() private _confirmRevert = false;
  @state() private _errorMessage: string | null = null;

  @query("#csv-file-input")
  private _fileInput?: HTMLInputElement;

  #studioContext?: MerchelloProductImportExportWorkspaceContext;
  #notificationContext?: UmbNotificationContext;
  #pollTimer?: ReturnType<typeof setInterval>;
  #isConnected = false;

  constructor() {
    super();
    this.consumeContext(UMB_NOTIFICATION_CONTEXT, (ctx) => {
      this.#notificationContext = ctx;
    });
    this.consumeContext(MERCHELLO_DATA_SYNC_STUDIO_CONTEXT, (ctx) => {
      this.#studioContext = ctx;
      if (!ctx) return;

      this.observe(ctx.selectedEntity, (entity) => {
        if (entity !== undefined && !this._session) {
          this._entityType = entity;
        }
      });

      this.observe(ctx.activeSession, (session) => {
        if (session && session.id !== this._session?.id) {
          this._session = session;
          this._entityType = session.entityType;
          this._adapterAlias = session.sourceAdapterAlias;
          this._step = 1;
          this._pendingCellEdits = new Map();
          this._loadPresets(session.entityType);
        }
      });

      this.observe(ctx.liveProgress, (update) => {
        if (!update || !this._activeRun || update.runId !== this._activeRun.id) return;
        const progressPercent =
          update.totalItems > 0 ? Math.min(99, Math.round((update.processedItems / update.totalItems) * 100)) : 0;
        this._activeRun = {
          ...this._activeRun,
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
          progressPercent:
            update.status === DataSyncRunStatus.Completed || update.status === DataSyncRunStatus.CompletedWithErrors
              ? 100
              : progressPercent,
        };

        if (
          update.status !== DataSyncRunStatus.Queued &&
          update.status !== DataSyncRunStatus.Running
        ) {
          this._refreshRunDetails(update.runId);
        }
      });
    });
  }

  override connectedCallback(): void {
    super.connectedCallback();
    this.#isConnected = true;
    this._loadReferenceData();
    void this._loadDeepLinkedSession();
  }

  private async _loadDeepLinkedSession(): Promise<void> {
    const params = new URLSearchParams(window.location.search);
    const sessionId = params.get("sessionId")?.trim();
    if (!sessionId || this._session?.id === sessionId) return;

    const { data, error } = await MerchelloApi.getDataSyncSession(sessionId);
    if (!this.#isConnected) return;

    if (error || !data) {
      this._errorMessage = error?.message ?? "Failed to load staged import session.";
      return;
    }

    this._session = data;
    this._entityType = data.entityType;
    this._adapterAlias = data.sourceAdapterAlias;
    this._step = 3;
    this._pendingCellEdits = new Map();
    this.#studioContext?.setActiveSession(data);
    await Promise.all([this._loadPresets(data.entityType), this._loadGrid()]);
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    this.#isConnected = false;
    this._stopPolling();
  }

  private _stopPolling(): void {
    if (this.#pollTimer) {
      clearInterval(this.#pollTimer);
      this.#pollTimer = undefined;
    }
  }

  private async _loadReferenceData(): Promise<void> {
    const [whRes, taxRes] = await Promise.all([
      MerchelloApi.getWarehousesList(),
      MerchelloApi.getTaxGroups(),
    ]);
    if (!this.#isConnected) return;
    this._warehouses = whRes.data ?? [];
    this._taxGroups = taxRes.data ?? [];
  }

  private async _loadPresets(entityType: DataSyncEntityType): Promise<void> {
    const { data } = await MerchelloApi.getDataSyncPresets(entityType);
    if (!this.#isConnected) return;
    this._presets = data ?? [];
  }

  private _notify(type: "positive" | "warning" | "danger", headline: string, message: string): void {
    this.#notificationContext?.peek(type, { data: { headline, message } });
  }

  private async _handleFileSelected(file: File | null): Promise<void> {
    if (!file) return;
    this._isUploading = true;
    this._errorMessage = null;

    const { data, error } = await MerchelloApi.uploadDataSyncSession(
      file,
      this._adapterAlias ? this._entityType : null,
      this._adapterAlias || null
    );

    if (!this.#isConnected) return;
    this._isUploading = false;

    if (error || !data) {
      this._errorMessage = error?.message ?? "Failed to upload and inspect CSV file.";
      return;
    }

    this._session = data;
    this._entityType = data.entityType;
    this._adapterAlias = data.sourceAdapterAlias;
    this._activeRun = null;
    this._pendingCellEdits = new Map();
    this.#studioContext?.setActiveSession(data);
    await this._loadPresets(data.entityType);
    this._notify(
      "positive",
      "File inspected",
      `Detected ${data.entityTypeLabel} (${formatNumber(data.totalRows, 0)} rows · ${data.fileHealth.detectedEncoding}).`
    );
  }

  private _handleDrop(event: DragEvent): void {
    event.preventDefault();
    this._isDragOver = false;
    const file = event.dataTransfer?.files?.[0] ?? null;
    this._handleFileSelected(file);
  }

  private async _applyAutoFix(code: string): Promise<void> {
    if (!this._session) return;
    this._isUpdatingSession = true;
    this._errorMessage = null;

    const { data, error } = await MerchelloApi.applyDataSyncAutoFix(this._session.id, code);
    if (!this.#isConnected) return;
    this._isUpdatingSession = false;

    if (error || !data) {
      this._errorMessage = error?.message ?? "Failed to apply auto-fix.";
      return;
    }

    this._session = data;
    this._notify("positive", "Auto-fix applied", "File re-validated with updated data.");
    if (this._step === 3) {
      await this._loadGrid();
    }
  }

  private async _updateSession(patch: {
    entityType?: DataSyncEntityType;
    sourceAdapterAlias?: string;
    columnMappings?: DataSyncColumnMappingDto[];
    options?: DataSyncImportOptionsDto;
  }): Promise<void> {
    if (!this._session) return;
    this._isUpdatingSession = true;
    this._errorMessage = null;

    const { data, error } = await MerchelloApi.updateDataSyncSession(this._session.id, patch);
    if (!this.#isConnected) return;
    this._isUpdatingSession = false;

    if (error || !data) {
      this._errorMessage = error?.message ?? "Failed to update session configuration.";
      return;
    }

    this._session = data;
    this._entityType = data.entityType;
    this._adapterAlias = data.sourceAdapterAlias;
    if (patch.entityType !== undefined) {
      await this._loadPresets(data.entityType);
    }
    if (this._step === 3) {
      await this._loadGrid();
    }
  }

  private _handleMappingChange(sourceHeader: string, targetField: string): void {
    if (!this._session) return;
    const nextMappings = this._session.columnMappings.map((m) =>
      m.sourceHeader === sourceHeader
        ? { ...m, targetField: targetField || null, confidence: targetField ? "manual" : "unmapped" }
        : m
    );
    this._updateSession({ columnMappings: nextMappings });
  }

  private _updateOption<K extends keyof DataSyncImportOptionsDto>(key: K, value: DataSyncImportOptionsDto[K]): void {
    if (!this._session) return;
    const nextOptions: DataSyncImportOptionsDto = {
      ...this._session.options,
      [key]: value,
    };
    this._updateSession({ options: nextOptions });
  }

  private _updateLocationWarehouse(location: string, warehouseId: string): void {
    if (!this._session) return;
    const nextMap = { ...this._session.options.locationWarehouseMap };
    if (warehouseId) {
      nextMap[location] = warehouseId;
    } else {
      delete nextMap[location];
    }
    this._updateOption("locationWarehouseMap", nextMap);
  }

  private async _savePreset(): Promise<void> {
    if (!this._session || !this._presetName.trim()) return;
    const { data, error } = await MerchelloApi.saveDataSyncPreset({
      name: this._presetName.trim(),
      entityType: this._session.entityType,
      sourceAdapterAlias: this._session.sourceAdapterAlias,
      columnMappings: this._session.columnMappings,
      options: this._session.options,
    });
    if (!this.#isConnected) return;
    if (error || !data) {
      this._notify("danger", "Save preset failed", error?.message ?? "Unable to save preset.");
      return;
    }

    this._presetName = "";
    this._notify("positive", "Preset saved", `Saved mapping preset "${data.name}".`);
    await this._loadPresets(this._session.entityType);
  }

  private async _applyPreset(presetId: string): Promise<void> {
    const preset = this._presets.find((p) => p.id === presetId);
    if (!preset || !this._session) return;
    await this._updateSession({
      sourceAdapterAlias: preset.sourceAdapterAlias,
      columnMappings: preset.columnMappings,
      options: preset.options ?? this._session.options,
    });
    this._notify("positive", "Preset loaded", `Applied preset "${preset.name}".`);
  }

  private async _goToStep(targetStep: WorkbenchStep): Promise<void> {
    this._step = targetStep;
    if (targetStep === 3 && this._session) {
      await this._loadGrid();
    }
  }

  private async _loadGrid(): Promise<void> {
    if (!this._session) return;
    this._isLoadingGrid = true;
    const { data } = await MerchelloApi.getDataSyncGrid(this._session.id, {
      filter: this._gridFilter,
      search: this._gridSearch || undefined,
      page: this._gridPageNum,
      pageSize: 30,
    });
    if (!this.#isConnected) return;
    this._gridPage = data ?? null;
    this._isLoadingGrid = false;
  }

  private _handleCellInput(rowNumber: number, columnName: string, value: string): void {
    const next = new Map(this._pendingCellEdits);
    next.set(`${rowNumber}::${columnName}`, { rowNumber, columnName, value });
    this._pendingCellEdits = next;
  }

  private async _savePendingCellEdits(): Promise<void> {
    if (!this._session || this._pendingCellEdits.size === 0) return;
    this._isUpdatingSession = true;
    const overrides = Array.from(this._pendingCellEdits.values());
    const { data, error } = await MerchelloApi.patchDataSyncCells(this._session.id, { overrides });
    if (!this.#isConnected) return;
    this._isUpdatingSession = false;

    if (error || !data) {
      this._errorMessage = error?.message ?? "Failed to save cell edits.";
      return;
    }

    this._session = data;
    this._pendingCellEdits = new Map();
    this._notify("positive", "Edits applied", `Saved ${overrides.length} cell edit(s) and re-validated.`);
    await this._loadGrid();
  }

  private async _commitImport(): Promise<void> {
    if (!this._session) return;
    this._isCommitting = true;
    this._errorMessage = null;

    const { data, error } = await MerchelloApi.commitDataSyncSession(this._session.id);
    if (!this.#isConnected) return;
    this._isCommitting = false;

    if (error || !data) {
      this._errorMessage = error?.message ?? "Could not start import run.";
      return;
    }

    this._activeRun = data;
    this.#studioContext?.setActiveRun(data);
    this._step = 5;
    this._startPolling(data.id);
  }

  private _startPolling(runId: string): void {
    this._stopPolling();
    this.#pollTimer = setInterval(() => {
      this._refreshRunDetails(runId);
    }, 1500);
  }

  private async _refreshRunDetails(runId: string): Promise<void> {
    const { data } = await MerchelloApi.getDataSyncRun(runId);
    if (!this.#isConnected || !data) return;

    this._activeRun = data;
    if (data.status !== DataSyncRunStatus.Queued && data.status !== DataSyncRunStatus.Running) {
      this._stopPolling();
    }
  }

  private async _cancelActiveRun(): Promise<void> {
    if (!this._activeRun) return;
    const { data, error } = await MerchelloApi.cancelDataSyncRun(this._activeRun.id);
    if (!this.#isConnected) return;
    if (error) {
      this._notify("danger", "Cancel failed", error.message);
      return;
    }
    if (data) this._activeRun = data;
  }

  private async _revertActiveRun(): Promise<void> {
    if (!this._activeRun) return;
    this._isReverting = true;
    this._confirmRevert = false;
    const { data, error } = await MerchelloApi.revertDataSyncRun(this._activeRun.id);
    if (!this.#isConnected) return;
    this._isReverting = false;

    if (error || !data) {
      this._notify("danger", "Revert failed", error?.message ?? "Unable to revert run.");
      return;
    }

    this._activeRun = data;
    this._notify("positive", "Run reverted", data.stageMessage ?? "Imported records were reverted.");
  }

  private async _downloadArtifact(kind: "errors" | "redirects"): Promise<void> {
    if (!this._activeRun) return;
    const { blob, fileName, error } = await MerchelloApi.downloadDataSyncArtifact(this._activeRun.id, kind);
    if (!this.#isConnected) return;
    if (error || !blob) {
      this._notify("danger", "Download failed", error?.message ?? "Artifact unavailable.");
      return;
    }
    triggerBlobDownload(blob, fileName ?? `merchello-${kind}.csv`);
  }

  private _startNewImport(nextEntity?: DataSyncEntityType): void {
    this._stopPolling();
    this._session = null;
    this._activeRun = null;
    this._gridPage = null;
    this._pendingCellEdits = new Map();
    this._errorMessage = null;
    this._confirmRevert = false;
    this._step = 1;
    if (nextEntity !== undefined) {
      this._entityType = nextEntity;
      this.#studioContext?.setSelectedEntity(nextEntity);
    }
    this.#studioContext?.setActiveSession(null);
  }

  override render() {
    const steps: Array<{ num: WorkbenchStep; label: string }> = [
      { num: 1, label: "1. Upload & Hygiene" },
      { num: 2, label: "2. Column Mapping" },
      { num: 3, label: "3. Options & Repair" },
      { num: 4, label: "4. Dry-Run Diff" },
      { num: 5, label: "5. Run & Verify" },
    ];

    return html`
      <div class="workbench-page">
        <div class="stepper" role="navigation" aria-label="Import workflow steps">
          ${steps.map((s) => {
            const unlocked = s.num === 1 || (this._session !== null && s.num <= 4) || (s.num === 5 && this._activeRun !== null);
            return html`
              <button
                type="button"
                class="step-pill ${this._step === s.num ? "active" : ""} ${this._step > s.num ? "completed" : ""}"
                ?disabled=${!unlocked}
                @click=${() => this._goToStep(s.num)}>
                ${s.label}
              </button>
            `;
          })}
          ${this._session
            ? html`
                <div class="stepper-right">
                  <span class="file-chip">${this._session.originalFileName}</span>
                  <uui-button label="Start over with a new file" look="outline" compact @click=${() => this._startNewImport()}>
                    New File
                  </uui-button>
                </div>
              `
            : nothing}
        </div>

        ${this._errorMessage
          ? html`<div class="alert-danger" role="alert">${this._errorMessage}</div>`
          : nothing}

        ${this._step === 1 ? this._renderStep1Upload() : nothing}
        ${this._step === 2 ? this._renderStep2Mapping() : nothing}
        ${this._step === 3 ? this._renderStep3ReviewAndRepair() : nothing}
        ${this._step === 4 ? this._renderStep4DryRun() : nothing}
        ${this._step === 5 ? this._renderStep5LiveExecution() : nothing}
      </div>
    `;
  }

  private _renderStep1Upload() {
    const session = this._session;
    const health = session?.fileHealth;

    const entitySelectOptions = [
      { name: "Products & Media", value: String(DataSyncEntityType.Products), selected: this._entityType === DataSyncEntityType.Products },
      { name: "Warehouse Inventory", value: String(DataSyncEntityType.Inventory), selected: this._entityType === DataSyncEntityType.Inventory },
      { name: "Customers & Addresses", value: String(DataSyncEntityType.Customers), selected: this._entityType === DataSyncEntityType.Customers },
      { name: "Historical Orders", value: String(DataSyncEntityType.Orders), selected: this._entityType === DataSyncEntityType.Orders },
    ];

    const adapterSelectOptions = [
      { name: "Auto-detect (Recommended)", value: "", selected: this._adapterAlias === "" },
      { name: "Shopify CSV (2025/2026 Native)", value: "shopify-csv", selected: this._adapterAlias === "shopify-csv" },
      { name: "Merchello Extended CSV", value: "merchello-extended-csv", selected: this._adapterAlias === "merchello-extended-csv" },
      { name: "Generic / Custom CSV", value: "generic-csv", selected: this._adapterAlias === "generic-csv" },
    ];

    return html`
      <uui-box headline="Step 1: Upload CSV / TSV &amp; Pre-Flight File Health">
        <div class="upload-controls">
          <div class="control-group">
            <uui-label for="wb-entity">Entity type</uui-label>
            <uui-select
              id="wb-entity"
              label="Select import entity type"
              .options=${entitySelectOptions}
              @change=${(e: Event) => {
                const next = Number((e.target as HTMLSelectElement).value) as DataSyncEntityType;
                this._entityType = next;
                if (this._session) {
                  this._updateSession({ entityType: next });
                }
              }}>
            </uui-select>
          </div>

          <div class="control-group">
            <uui-label for="wb-adapter">Source format</uui-label>
            <uui-select
              id="wb-adapter"
              label="Select source CSV adapter"
              .options=${adapterSelectOptions}
              @change=${(e: Event) => {
                const next = (e.target as HTMLSelectElement).value;
                this._adapterAlias = next;
                if (this._session && next) {
                  this._updateSession({ sourceAdapterAlias: next });
                }
              }}>
            </uui-select>
          </div>
        </div>

        <div
          class="dropzone ${this._isDragOver ? "drag-over" : ""}"
          @dragover=${(e: DragEvent) => {
            e.preventDefault();
            this._isDragOver = true;
          }}
          @dragleave=${() => {
            this._isDragOver = false;
          }}
          @drop=${this._handleDrop}>
          <input
            id="csv-file-input"
            type="file"
            accept=".csv,.tsv,.txt,text/csv,text/tab-separated-values"
            hidden
            @change=${(e: Event) => {
              const input = e.target as HTMLInputElement;
              this._handleFileSelected(input.files?.[0] ?? null);
              input.value = "";
            }} />
          ${this._isUploading
            ? html`<uui-loader></uui-loader><p>Analyzing encoding, delimiters, mojibake, and headers...</p>`
            : html`
                <uui-icon name="icon-page-up" class="drop-icon"></uui-icon>
                <p><strong>Drag &amp; drop your CSV or TSV file here</strong></p>
                <p class="muted">Supports Shopify 2025/2026 exports, Merchello Extended CSV, or any spreadsheet up to 50 MB.</p>
                <uui-button
                  label="Choose CSV file"
                  look="primary"
                  color="positive"
                  @click=${() => this._fileInput?.click()}>
                  Choose File
                </uui-button>
              `}
        </div>
      </uui-box>

      ${session && health
        ? html`
            <uui-box headline="File Health &amp; Encoding Inspector">
              <div class="health-grid">
                <div class="health-stat">
                  <span>Encoding</span>
                  <strong>${health.detectedEncoding}</strong>
                </div>
                <div class="health-stat">
                  <span>Delimiter</span>
                  <strong>${health.detectedDelimiter === "\\t" ? "Tab (TSV)" : `"${health.detectedDelimiter}"`}</strong>
                </div>
                <div class="health-stat">
                  <span>Rows / Records</span>
                  <strong>${formatNumber(session.totalRows, 0)} rows · ${formatNumber(session.distinctEntityCount, 0)} ${session.entityTypeLabel.toLowerCase()}</strong>
                </div>
                <div class="health-stat">
                  <span>File Size</span>
                  <strong>${formatFileSize(session.fileSizeBytes)}</strong>
                </div>
                <div class="health-stat">
                  <span>Mojibake Hits</span>
                  <strong class=${health.mojibakeHitCount > 0 ? "text-warn" : "text-ok"}>${formatNumber(health.mojibakeHitCount, 0)}</strong>
                </div>
                <div class="health-stat">
                  <span>Shopify CDN HTML Images</span>
                  <strong>${formatNumber(health.embeddedShopifyCdnImageCount, 0)}</strong>
                </div>
              </div>

              ${health.suggestions.length > 0
                ? html`
                    <div class="suggestions-list">
                      ${health.suggestions.map(
                        (s) => html`
                          <div class="suggestion-row">
                            <div>
                              <strong>${s.title}</strong>
                              <p class="muted">${s.description}</p>
                            </div>
                            ${s.applied
                              ? html`<uui-tag color="positive" look="primary">Applied</uui-tag>`
                              : html`
                                  <uui-button
                                    label=${s.title}
                                    look="primary"
                                    compact
                                    ?disabled=${this._isUpdatingSession}
                                    @click=${() => this._applyAutoFix(s.code)}>
                                    Fix (${formatNumber(s.affectedCount, 0)})
                                  </uui-button>
                                `}
                          </div>
                        `
                      )}
                    </div>
                  `
                : html`<p class="ok-banner">No encoding, quote, or mojibake issues detected.</p>`}

              <div class="step-footer">
                <div></div>
                <uui-button
                  label="Continue to column mapping"
                  look="primary"
                  color="positive"
                  @click=${() => this._goToStep(2)}>
                  Continue to Column Mapping &rarr;
                </uui-button>
              </div>
            </uui-box>
          `
        : nothing}
    `;
  }

  private _renderStep2Mapping() {
    if (!this._session) return nothing;
    const session = this._session;
    const stats = computeMappingStats(session.columnMappings, session.targetFields);

    // Group target fields for clean <optgroup> dropdowns
    const groups = new Map<string, typeof session.targetFields>();
    for (const f of session.targetFields) {
      const list = groups.get(f.group) ?? [];
      list.push(f);
      groups.set(f.group, list);
    }

    return html`
      <uui-box headline="Step 2: Smart Column Mapping &amp; Presets">
        <div class="mapping-summary-bar">
          <div class="summary-pills">
            <span class="chip">Mapped: <strong>${stats.mappedColumns}</strong> / ${stats.totalColumns}</span>
            <span class="chip">Exact Matches: <strong>${stats.exactMatches}</strong></span>
            <span class="chip ${stats.missingRequiredLabels.length > 0 ? "chip-danger" : "chip-ok"}">
              Required Fields: <strong>${stats.requiredMapped}</strong> / ${stats.requiredTotal}
            </span>
          </div>

          <div class="preset-controls">
            ${this._presets.length > 0
              ? html`
                  <select
                    class="native-select"
                    aria-label="Load saved mapping preset"
                    @change=${(e: Event) => {
                      const val = (e.target as HTMLSelectElement).value;
                      if (val) this._applyPreset(val);
                    }}>
                    <option value="">Load preset...</option>
                    ${this._presets.map((p) => html`<option value=${p.id}>${p.name}</option>`)}
                  </select>
                `
              : nothing}
            <uui-input
              label="New preset name"
              placeholder="Preset name..."
              .value=${this._presetName}
              @input=${(e: Event) => {
                this._presetName = (e.target as HTMLInputElement).value;
              }}>
            </uui-input>
            <uui-button
              label="Save current mapping preset"
              look="secondary"
              ?disabled=${!this._presetName.trim()}
              @click=${this._savePreset}>
              Save Preset
            </uui-button>
          </div>
        </div>

        ${stats.missingRequiredLabels.length > 0
          ? html`
              <div class="alert-danger" role="alert">
                Missing required field mapping(s): ${stats.missingRequiredLabels.join(", ")}
              </div>
            `
          : nothing}

        <div class="table-wrap">
          <uui-table class="clean-table">
            <uui-table-head>
              <uui-table-head-cell>CSV Column Header</uui-table-head-cell>
              <uui-table-head-cell>Sample Values</uui-table-head-cell>
              <uui-table-head-cell>Match</uui-table-head-cell>
              <uui-table-head-cell>Merchello Target Field</uui-table-head-cell>
            </uui-table-head>
            ${session.columnMappings.map(
              (m) => html`
                <uui-table-row>
                  <uui-table-cell><strong>${m.sourceHeader}</strong></uui-table-cell>
                  <uui-table-cell>
                    <div class="sample-pills">
                      ${m.sampleValues.length === 0
                        ? html`<span class="muted">(empty)</span>`
                        : m.sampleValues.map((sv) => html`<span class="sample-pill">${sv}</span>`)}
                    </div>
                  </uui-table-cell>
                  <uui-table-cell>
                    ${m.targetField
                      ? html`<span class="status-badge ${m.confidence === "exact" ? "status-positive" : "status-info"}">${m.confidence}</span>`
                      : html`<span class="status-badge status-default">ignored</span>`}
                  </uui-table-cell>
                  <uui-table-cell>
                    <select
                      class="native-select"
                      aria-label="Target field for ${m.sourceHeader}"
                      .value=${m.targetField ?? ""}
                      ?disabled=${this._isUpdatingSession}
                      @change=${(e: Event) =>
                        this._handleMappingChange(m.sourceHeader, (e.target as HTMLSelectElement).value)}>
                      <option value="">-- Ignore column --</option>
                      ${Array.from(groups.entries()).map(
                        ([groupName, fields]) => html`
                          <optgroup label=${groupName}>
                            ${fields.map(
                              (f) => html`
                                <option value=${f.key} ?selected=${m.targetField === f.key}>
                                  ${f.label}${f.required ? " *" : ""}
                                </option>
                              `
                            )}
                          </optgroup>
                        `
                      )}
                    </select>
                  </uui-table-cell>
                </uui-table-row>
              `
            )}
          </uui-table>
        </div>

        <div class="step-footer">
          <uui-button label="Back to Upload" look="secondary" @click=${() => this._goToStep(1)}>
            &larr; Back
          </uui-button>
          <uui-button
            label="Continue to Options &amp; Inline Repair"
            look="primary"
            color="positive"
            ?disabled=${stats.missingRequiredLabels.length > 0 || this._isUpdatingSession}
            @click=${() => this._goToStep(3)}>
            Continue to Options &amp; Repair &rarr;
          </uui-button>
        </div>
      </uui-box>
    `;
  }

  private _renderStep3ReviewAndRepair() {
    if (!this._session) return nothing;
    const session = this._session;
    const validation = session.validation;

    return html`
      ${this._renderEntityOptionsBox(session)}

      <uui-box headline="Pre-Flight Issue Triage">
        ${validation
          ? html`
              <div class="summary-pills">
                <span class="chip ${validation.errorCount > 0 ? "chip-danger" : "chip-ok"}">
                  Blocking Errors: <strong>${formatNumber(validation.errorCount, 0)}</strong>
                </span>
                <span class="chip">Warnings: <strong>${formatNumber(validation.warningCount, 0)}</strong></span>
                <span class="chip">Info: <strong>${formatNumber(validation.infoCount, 0)}</strong></span>
                <span class="chip">Valid Rows: <strong>${formatNumber(validation.validRowCount, 0)}</strong> / ${formatNumber(validation.totalRows, 0)}</span>
              </div>

              ${validation.groups.length === 0
                ? html`<p class="ok-banner">All rows passed validation with zero errors or warnings!</p>`
                : html`
                    <div class="issue-groups">
                      ${validation.groups.map(
                        (g) => html`
                          <div class="issue-group-row">
                            <div class="issue-group-info">
                              <span class="status-badge status-${g.severityCssClass}">${g.severityLabel} (${formatNumber(g.count, 0)})</span>
                              <strong>${g.sampleMessage}</strong>
                              ${g.sampleRowNumbers.length > 0
                                ? html`<span class="muted">Rows: ${g.sampleRowNumbers.join(", ")}${g.count > g.sampleRowNumbers.length ? "…" : ""}</span>`
                                : nothing}
                            </div>
                            ${g.autoFixCode
                              ? html`
                                  <uui-button
                                    label=${g.autoFixLabel || "Apply auto-fix"}
                                    look="primary"
                                    compact
                                    ?disabled=${this._isUpdatingSession}
                                    @click=${() => this._applyAutoFix(g.autoFixCode!)}>
                                    ${g.autoFixLabel || "Auto-Fix"}
                                  </uui-button>
                                `
                              : nothing}
                          </div>
                        `
                      )}
                    </div>
                  `}
            `
          : nothing}
      </uui-box>

      <uui-box headline="Inline Spreadsheet Inspector &amp; Cell Repair">
        <div class="grid-toolbar">
          <div class="filter-pills">
            ${(["all", "errors", "warnings", "valid"] as const).map(
              (f) => html`
                <uui-button
                  label="Filter grid by ${f}"
                  look=${this._gridFilter === f ? "primary" : "secondary"}
                  compact
                  @click=${() => {
                    this._gridFilter = f;
                    this._gridPageNum = 1;
                    this._loadGrid();
                  }}>
                  ${f.charAt(0).toUpperCase() + f.slice(1)}
                </uui-button>
              `
            )}
          </div>

          <div class="grid-search-actions">
            <uui-input
              label="Search rows"
              placeholder="Search SKU, email, handle..."
              .value=${this._gridSearch}
              @input=${(e: Event) => {
                this._gridSearch = (e.target as HTMLInputElement).value;
              }}
              @keydown=${(e: KeyboardEvent) => {
                if (e.key === "Enter") {
                  this._gridPageNum = 1;
                  this._loadGrid();
                }
              }}>
            </uui-input>
            <uui-button label="Search grid" look="secondary" compact @click=${() => {
              this._gridPageNum = 1;
              this._loadGrid();
            }}>
              Search
            </uui-button>
            ${this._pendingCellEdits.size > 0
              ? html`
                  <uui-button
                    label="Save cell edits and re-validate"
                    look="primary"
                    color="positive"
                    ?disabled=${this._isUpdatingSession}
                    @click=${this._savePendingCellEdits}>
                    Save ${this._pendingCellEdits.size} Edit(s) &amp; Re-Validate
                  </uui-button>
                `
              : nothing}
          </div>
        </div>

        ${this._isLoadingGrid
          ? html`<div class="state-box"><uui-loader></uui-loader><span>Loading spreadsheet rows...</span></div>`
          : !this._gridPage || this._gridPage.items.length === 0
            ? html`<p class="muted">No rows match the current filter.</p>`
            : html`
                <div class="table-wrap grid-scroll">
                  <table class="clean-table grid-table">
                    <thead>
                      <tr>
                        <th class="sticky-col">Row</th>
                        ${this._gridPage.columns.map((col) => html`<th>${col}</th>`)}
                      </tr>
                    </thead>
                    <tbody>
                      ${this._gridPage.items.map(
                        (row) => html`
                          <tr class="row-${row.status}">
                            <td class="row-num-cell sticky-col">${row.rowNumber}</td>
                            ${this._gridPage!.columns.map((col) => {
                              const editKey = `${row.rowNumber}::${col}`;
                              const pending = this._pendingCellEdits.get(editKey);
                              const cellValue = pending ? (pending.value ?? "") : (row.values[col] ?? "");
                              const cellIssues = row.cellIssues[col] ?? [];
                              const hasErr = cellIssues.some((i) => i.severityCssClass === "danger");
                              const hasWarn = cellIssues.some((i) => i.severityCssClass === "warning");
                              const tooltip = cellIssues.map((i) => i.message).join(" | ");
                              return html`
                                <td class="grid-cell ${hasErr ? "cell-err" : hasWarn ? "cell-warn" : ""}" title=${tooltip}>
                                  <input
                                    class="cell-input"
                                    aria-label="Row ${row.rowNumber} ${col}"
                                    .value=${cellValue}
                                    @input=${(e: Event) =>
                                      this._handleCellInput(row.rowNumber, col, (e.target as HTMLInputElement).value)} />
                                </td>
                              `;
                            })}
                          </tr>
                        `
                      )}
                    </tbody>
                  </table>
                </div>

                ${this._gridPage.totalPages > 1
                  ? html`
                      <div class="pager">
                        <uui-button
                          label="Previous grid page"
                          look="secondary"
                          compact
                          ?disabled=${!this._gridPage.hasPreviousPage}
                          @click=${() => {
                            this._gridPageNum--;
                            this._loadGrid();
                          }}>
                          Previous
                        </uui-button>
                        <span>Page ${this._gridPage.page} of ${this._gridPage.totalPages} (${formatNumber(this._gridPage.totalItems, 0)} rows)</span>
                        <uui-button
                          label="Next grid page"
                          look="secondary"
                          compact
                          ?disabled=${!this._gridPage.hasNextPage}
                          @click=${() => {
                            this._gridPageNum++;
                            this._loadGrid();
                          }}>
                          Next
                        </uui-button>
                      </div>
                    `
                  : nothing}
              `}

        <div class="step-footer">
          <uui-button label="Back to Column Mapping" look="secondary" @click=${() => this._goToStep(2)}>
            &larr; Back to Mapping
          </uui-button>
          <div class="step-footer-right">
            ${this._pendingCellEdits.size > 0
              ? html`<span class="pending-edits-note">Save ${this._pendingCellEdits.size} pending cell edit(s) before previewing diff</span>`
              : nothing}
            <uui-button
              label="Continue to Dry-Run Diff Preview"
              look="primary"
              color="positive"
              ?disabled=${this._isUpdatingSession || this._pendingCellEdits.size > 0}
              @click=${() => this._goToStep(4)}>
              Preview Dry-Run Diff &rarr;
            </uui-button>
          </div>
        </div>
      </uui-box>
    `;
  }

  private _renderEntityOptionsBox(session: DataSyncSessionDto) {
    const opts = session.options;
    const preview = session.dryRunPreview;

    return html`
      <uui-box headline="Import Options (${session.entityTypeLabel})">
        <div class="options-grid">
          <div class="control-group">
            <uui-label for="opt-update-mode">Duplicate Handling / Update Mode</uui-label>
            <select
              id="opt-update-mode"
              class="native-select"
              aria-label="Update mode"
              .value=${String(opts.updateMode)}
              @change=${(e: Event) =>
                this._updateOption("updateMode", Number((e.target as HTMLSelectElement).value) as DataSyncUpdateMode)}>
              <option value=${DataSyncUpdateMode.CreateAndUpdate}>Create new &amp; update existing</option>
              <option value=${DataSyncUpdateMode.CreateOnly}>Create new only (skip existing)</option>
              <option value=${DataSyncUpdateMode.PatchNonEmpty}>Patch non-empty fields only</option>
            </select>
          </div>

          ${session.entityType !== DataSyncEntityType.Customers && this._warehouses.length > 0
            ? html`
                <div class="control-group">
                  <uui-label for="opt-warehouse">Default Warehouse</uui-label>
                  <select
                    id="opt-warehouse"
                    class="native-select"
                    aria-label="Default warehouse"
                    .value=${opts.defaultWarehouseId ?? ""}
                    @change=${(e: Event) =>
                      this._updateOption("defaultWarehouseId", (e.target as HTMLSelectElement).value || null)}>
                    <option value="">Auto (First configured warehouse)</option>
                    ${this._warehouses.map((w) => html`<option value=${w.id}>${w.name}</option>`)}
                  </select>
                </div>
              `
            : nothing}

          ${session.entityType === DataSyncEntityType.Products
            ? html`
                <div class="control-group">
                  <uui-label for="opt-tax-mode">Product Prices in CSV</uui-label>
                  <select
                    id="opt-tax-mode"
                    class="native-select"
                    aria-label="Product tax price mode"
                    .value=${String(opts.taxPriceMode)}
                    @change=${(e: Event) =>
                      this._updateOption("taxPriceMode", Number((e.target as HTMLSelectElement).value) as DataSyncTaxPriceMode)}>
                    <option value=${DataSyncTaxPriceMode.NetExcludingTax}>NET (Excluding Tax — store as-is)</option>
                    <option value=${DataSyncTaxPriceMode.GrossIncludingTax}>GROSS (Including Tax — convert to NET)</option>
                  </select>
                </div>

                ${opts.taxPriceMode === DataSyncTaxPriceMode.GrossIncludingTax
                  ? html`
                      <div class="control-group">
                        <uui-label for="opt-tax-rate">Source Tax Rate % (e.g. 20)</uui-label>
                        <uui-input
                          id="opt-tax-rate"
                          type="number"
                          label="Source tax rate percent"
                          placeholder="Use Tax Group rate"
                          .value=${opts.sourceTaxRatePercent !== null ? String(opts.sourceTaxRatePercent) : ""}
                          @change=${(e: Event) => {
                            const raw = (e.target as HTMLInputElement).value.trim();
                            this._updateOption("sourceTaxRatePercent", raw ? Number(raw) : null);
                          }}>
                        </uui-input>
                      </div>
                    `
                  : nothing}

                ${this._taxGroups.length > 0
                  ? html`
                      <div class="control-group">
                        <uui-label for="opt-tax-group">Default Tax Group (Taxable Products)</uui-label>
                        <select
                          id="opt-tax-group"
                          class="native-select"
                          aria-label="Default tax group"
                          .value=${opts.defaultTaxGroupId ?? ""}
                          @change=${(e: Event) =>
                            this._updateOption("defaultTaxGroupId", (e.target as HTMLSelectElement).value || null)}>
                          <option value="">Auto (Store default tax group)</option>
                          ${this._taxGroups.map(
                            (tg) => html`<option value=${tg.id}>${tg.name} (${formatNumber(tg.taxPercentage, 1)}%)</option>`
                          )}
                        </select>
                      </div>
                    `
                  : nothing}

                <div class="control-group">
                  <uui-label for="opt-url-mode">Product URL Preservation Strategy</uui-label>
                  <select
                    id="opt-url-mode"
                    class="native-select"
                    aria-label="Product URL preservation strategy"
                    .value=${String(opts.urlMode)}
                    @change=${(e: Event) =>
                      this._updateOption("urlMode", Number((e.target as HTMLSelectElement).value) as DataSyncUrlMode)}>
                    <option value=${DataSyncUrlMode.PreserveSourcePrefix}>Preserve /products/{handle} URLs (Recommended for SEO)</option>
                    <option value=${DataSyncUrlMode.RootHandleWithRedirects}>Use /{handle} + Generate 301 Redirect Map CSV</option>
                  </select>
                </div>

                ${opts.urlMode === DataSyncUrlMode.PreserveSourcePrefix
                  ? html`
                      <div class="control-group">
                        <uui-label for="opt-url-prefix">URL Prefix</uui-label>
                        <uui-input
                          id="opt-url-prefix"
                          label="Product URL prefix"
                          .value=${opts.urlPrefix || "products"}
                          @change=${(e: Event) =>
                            this._updateOption("urlPrefix", (e.target as HTMLInputElement).value.trim() || "products")}>
                        </uui-input>
                      </div>
                    `
                  : nothing}

                <div class="toggle-group">
                  <uui-toggle
                    label="Download and re-host embedded Shopify CDN images in HTML descriptions"
                    .checked=${opts.localizeBodyHtmlImages}
                    @change=${(e: Event) =>
                      this._updateOption("localizeBodyHtmlImages", (e.target as HTMLInputElement).checked)}>
                    Localize Body (HTML) Shopify CDN Images
                  </uui-toggle>
                  <uui-toggle
                    label="Normalize slugified option values like a-1 and white without changing URLs"
                    .checked=${opts.normalizeOptionValues}
                    @change=${(e: Event) =>
                      this._updateOption("normalizeOptionValues", (e.target as HTMLInputElement).checked)}>
                    Normalize Option Labels (e.g. a-1 &rarr; A1, white &rarr; White)
                  </uui-toggle>
                  <uui-toggle
                    label="Continue importing products even if an external image fails to download"
                    .checked=${opts.continueOnImageFailure}
                    @change=${(e: Event) =>
                      this._updateOption("continueOnImageFailure", (e.target as HTMLInputElement).checked)}>
                    Continue on image download failure
                  </uui-toggle>
                </div>
              `
            : nothing}

          ${session.entityType === DataSyncEntityType.Inventory
            ? html`
                <div class="control-group">
                  <uui-label for="opt-stock-src">Stock Quantity Source</uui-label>
                  <select
                    id="opt-stock-src"
                    class="native-select"
                    aria-label="Stock quantity source"
                    .value=${String(opts.inventoryStockSource)}
                    @change=${(e: Event) =>
                      this._updateOption("inventoryStockSource", Number((e.target as HTMLSelectElement).value) as DataSyncInventoryStockSource)}>
                    <option value=${DataSyncInventoryStockSource.Available}>Available (excludes open committed orders — Recommended)</option>
                    <option value=${DataSyncInventoryStockSource.OnHand}>On Hand (physical total stock)</option>
                  </select>
                </div>
              `
            : nothing}

          ${session.entityType === DataSyncEntityType.Customers
            ? html`
                <div class="control-group">
                  <uui-label for="opt-missing-email">Blank Email Policy</uui-label>
                  <select
                    id="opt-missing-email"
                    class="native-select"
                    aria-label="Blank email policy"
                    .value=${String(opts.missingEmailPolicy)}
                    @change=${(e: Event) =>
                      this._updateOption("missingEmailPolicy", Number((e.target as HTMLSelectElement).value) as DataSyncMissingEmailPolicy)}>
                    <option value=${DataSyncMissingEmailPolicy.SynthesizePlaceholder}>Synthesize deterministic placeholder email (preserves orders)</option>
                    <option value=${DataSyncMissingEmailPolicy.Skip}>Skip rows without email</option>
                    <option value=${DataSyncMissingEmailPolicy.FlagForReview}>Block import until edited inline</option>
                  </select>
                </div>
              `
            : nothing}

          ${session.entityType === DataSyncEntityType.Orders
            ? html`
                <div class="control-group">
                  <uui-label for="opt-fx-mode">Payment &amp; FX Rounding Policy</uui-label>
                  <select
                    id="opt-fx-mode"
                    class="native-select"
                    aria-label="Payment reconciliation mode"
                    .value=${String(opts.paymentReconciliationMode)}
                    @change=${(e: Event) =>
                      this._updateOption("paymentReconciliationMode", Number((e.target as HTMLSelectElement).value) as DataSyncPaymentReconciliationMode)}>
                    <option value=${DataSyncPaymentReconciliationMode.TrustSourceFinancialStatus}>Trust Shopify Financial Status (Recommended for FX drift)</option>
                    <option value=${DataSyncPaymentReconciliationMode.StrictSourceAmounts}>Strict Source Amounts (exact Outstanding/Refund columns)</option>
                  </select>
                </div>
                <div class="control-group">
                  <uui-label for="opt-inv-prefix">Invoice Number Prefix Override (Optional)</uui-label>
                  <uui-input
                    id="opt-inv-prefix"
                    label="Invoice number prefix override"
                    placeholder="Leave blank to preserve exact source numbers (e.g. JITS-1001)"
                    .value=${opts.invoiceNumberPrefixOverride ?? ""}
                    @change=${(e: Event) =>
                      this._updateOption("invoiceNumberPrefixOverride", (e.target as HTMLInputElement).value.trim() || null)}>
                  </uui-input>
                </div>
                <div class="toggle-group">
                  <uui-toggle
                    label="Backfill line item cost of goods from matched catalog products"
                    .checked=${opts.backfillLineItemCostFromProduct}
                    @change=${(e: Event) =>
                      this._updateOption("backfillLineItemCostFromProduct", (e.target as HTMLInputElement).checked)}>
                    Backfill COGS from linked catalog products
                  </uui-toggle>
                </div>
              `
            : nothing}
        </div>

        ${preview && preview.detectedLocations.length > 0 && this._warehouses.length > 0
          ? html`
              <div class="location-map">
                <strong>Detected Source Locations &rarr; Merchello Warehouses</strong>
                ${preview.detectedLocations.map(
                  (loc) => html`
                    <div class="location-row">
                      <span>${loc}</span>
                      <select
                        class="native-select"
                        aria-label="Map location ${loc} to warehouse"
                        .value=${opts.locationWarehouseMap[loc] ?? ""}
                        @change=${(e: Event) =>
                          this._updateLocationWarehouse(loc, (e.target as HTMLSelectElement).value)}>
                        <option value="">Use Default Warehouse</option>
                        ${this._warehouses.map((w) => html`<option value=${w.id}>${w.name}</option>`)}
                      </select>
                    </div>
                  `
                )}
              </div>
            `
          : nothing}
      </uui-box>
    `;
  }

  private _renderStep4DryRun() {
    if (!this._session) return nothing;
    const session = this._session;
    const preview = session.dryRunPreview;
    const validation = session.validation;
    const hasBlockingErrors = (validation?.errorCount ?? 0) > 0;

    return html`
      <uui-box headline="Step 4: Dry-Run Diff Preview (Zero Database Changes Yet)">
        ${hasBlockingErrors
          ? html`
              <div class="alert-danger" role="alert">
                ${formatNumber(validation?.errorCount ?? 0, 0)} blocking validation error(s) must be resolved in Step 3 before starting the import.
              </div>
            `
          : nothing}

        ${preview
          ? html`
              <div class="kpi-strip">
                <div class="kpi-card">
                  <span>Will Create</span>
                  <strong class="text-ok">${formatNumber(preview.willCreateCount, 0)}</strong>
                </div>
                <div class="kpi-card">
                  <span>Will Update</span>
                  <strong>${formatNumber(preview.willUpdateCount, 0)}</strong>
                </div>
                <div class="kpi-card">
                  <span>Will Skip</span>
                  <strong>${formatNumber(preview.willSkipCount, 0)}</strong>
                </div>
                ${preview.variantCount > 0
                  ? html`
                      <div class="kpi-card">
                        <span>Variants / Media</span>
                        <strong>${formatNumber(preview.variantCount, 0)} variants</strong>
                        <span class="muted">${formatNumber(preview.imagesToDownloadCount, 0)} product imgs · ${formatNumber(preview.bodyHtmlImagesToLocalizeCount, 0)} HTML imgs</span>
                      </div>
                    `
                  : nothing}
                ${preview.customerLinkRatePercent !== null
                  ? html`
                      <div class="kpi-card">
                        <span>Customer Linkage</span>
                        <strong class="text-ok">${formatNumber(preview.customerLinkRatePercent, 1)}%</strong>
                        <span class="muted">${formatNumber(preview.autoCreateCustomerCount, 0)} auto-create</span>
                      </div>
                    `
                  : nothing}
                ${preview.productLineItemLinkRatePercent !== null
                  ? html`
                      <div class="kpi-card">
                        <span>Product Line Linkage</span>
                        <strong class="text-ok">${formatNumber(preview.productLineItemLinkRatePercent, 1)}%</strong>
                        <span class="muted">${formatNumber(preview.skuMatchedLineItemCount, 0)} SKU · ${formatNumber(preview.legacyTitleMatchedLineItemCount, 0)} title</span>
                      </div>
                    `
                  : nothing}
              </div>

              ${preview.orderNumberRange
                ? html`<p class="meta-line"><strong>Order Number Range:</strong> ${preview.orderNumberRange} · <strong>Detected Tax Mode:</strong> ${preview.detectedOrderTaxMode ?? "Auto"} · <strong>FX Drift Orders:</strong> ${formatNumber(preview.fxDriftOrderCount, 0)}</p>`
                : nothing}

              ${preview.openUnfulfilledPaidOrders.length > 0
                ? html`
                    <div class="warn-banner">
                      <strong>Open Paid Unfulfilled Orders (${preview.openUnfulfilledPaidOrders.length}):</strong>
                      ${preview.openUnfulfilledPaidOrders.join(", ")} — These will import as <em>ReadyToFulfill</em> so you can ship them after cutover.
                    </div>
                  `
                : nothing}

              ${preview.sampleUrlPreviews.length > 0
                ? html`
                    <h4>Product URL Preservation Preview</h4>
                    <div class="table-wrap">
                      <uui-table class="clean-table">
                        <uui-table-head>
                          <uui-table-head-cell>Handle</uui-table-head-cell>
                          <uui-table-head-cell>Source Shopify URL</uui-table-head-cell>
                          <uui-table-head-cell>Merchello URL</uui-table-head-cell>
                          <uui-table-head-cell>SEO Redirect</uui-table-head-cell>
                        </uui-table-head>
                        ${preview.sampleUrlPreviews.map(
                          (u) => html`
                            <uui-table-row>
                              <uui-table-cell>${u.handle}</uui-table-cell>
                              <uui-table-cell><code>${u.sourceUrl}</code></uui-table-cell>
                              <uui-table-cell><code>${u.targetUrl}</code></uui-table-cell>
                              <uui-table-cell>
                                ${u.sourceUrl === u.targetUrl
                                  ? html`<uui-tag color="positive" look="primary">Exact Match</uui-tag>`
                                  : html`<span class="status-badge status-warning">301 CSV Generated</span>`}
                              </uui-table-cell>
                            </uui-table-row>
                          `
                        )}
                      </uui-table>
                    </div>
                  `
                : nothing}

              ${preview.samplePricePreviews.length > 0 && session.options.taxPriceMode === DataSyncTaxPriceMode.GrossIncludingTax
                ? html`
                    <h4>Gross &rarr; Net Price Conversion Preview</h4>
                    <div class="table-wrap">
                      <uui-table class="clean-table">
                        <uui-table-head>
                          <uui-table-head-cell>SKU</uui-table-head-cell>
                          <uui-table-head-cell>CSV Price (Gross)</uui-table-head-cell>
                          <uui-table-head-cell>Tax Rate</uui-table-head-cell>
                          <uui-table-head-cell>Stored Merchello Price (NET)</uui-table-head-cell>
                        </uui-table-head>
                        ${preview.samplePricePreviews.map(
                          (p) => html`
                            <uui-table-row>
                              <uui-table-cell>${p.sku}</uui-table-cell>
                              <uui-table-cell>${formatCurrency(p.sourcePrice)}</uui-table-cell>
                              <uui-table-cell>${formatNumber(p.taxRatePercent, 1)}%</uui-table-cell>
                              <uui-table-cell><strong>${formatCurrency(p.storedNetPrice)}</strong></uui-table-cell>
                            </uui-table-row>
                          `
                        )}
                      </uui-table>
                    </div>
                  `
                : nothing}

              ${preview.historicalSafetyGuarantees.length > 0
                ? html`
                    <div class="safety-box">
                      <strong>Safety Guarantees Active for This Run</strong>
                      <ul>
                        ${preview.historicalSafetyGuarantees.map((g) => html`<li>${g}</li>`)}
                      </ul>
                    </div>
                  `
                : nothing}
            `
          : nothing}

        <div class="step-footer">
          <uui-button label="Back to Options &amp; Repair" look="secondary" @click=${() => this._goToStep(3)}>
            &larr; Back to Repair
          </uui-button>
          <uui-button
            label="Start Import Now"
            look="primary"
            color="positive"
            ?disabled=${hasBlockingErrors || this._isCommitting}
            @click=${this._commitImport}>
            ${this._isCommitting ? "Starting Import..." : `Commit & Import ${session.entityTypeLabel}`}
          </uui-button>
        </div>
      </uui-box>
    `;
  }

  private _renderStep5LiveExecution() {
    const run = this._activeRun;
    if (!run) return nothing;

    const isRunning = run.status === DataSyncRunStatus.Queued || run.status === DataSyncRunStatus.Running;
    const nextEntity = getNextMigrationEntity(run.entityType);

    return html`
      <uui-box headline="Step 5: Live Import Execution &amp; Verification">
        <div class="live-head">
          <div>
            <span class="status-badge status-${run.statusCssClass}">${run.statusLabel}</span>
            <strong>${run.entityTypeLabel} Import</strong>
            <p class="muted">${run.stageMessage || "Working..."}</p>
          </div>
          <div class="live-actions">
            ${run.canCancel
              ? html`<uui-button label="Cancel import" look="secondary" color="danger" @click=${this._cancelActiveRun}>Cancel Run</uui-button>`
              : nothing}
            ${run.canRevert
              ? this._confirmRevert
                ? html`
                    <uui-button label="Confirm revert run" look="primary" color="danger" ?disabled=${this._isReverting} @click=${this._revertActiveRun}>
                      ${this._isReverting ? "Reverting..." : "Confirm Revert Run"}
                    </uui-button>
                    <uui-button label="Keep imported data" look="secondary" @click=${() => {
                      this._confirmRevert = false;
                    }}>
                      Cancel
                    </uui-button>
                  `
                : html`
                    <uui-button label="Revert run" look="outline" color="danger" @click=${() => {
                      this._confirmRevert = true;
                    }}>
                      Revert Run
                    </uui-button>
                  `
              : nothing}
          </div>
        </div>

        <div class="progress-bar-track" role="progressbar" aria-valuenow=${run.progressPercent} aria-valuemin="0" aria-valuemax="100">
          <div class="progress-bar-fill ${run.statusCssClass}" style="width: ${run.progressPercent}%"></div>
        </div>

        <div class="kpi-strip">
          <div class="kpi-card"><span>Processed</span><strong>${formatNumber(run.itemsProcessed, 0)} / ${formatNumber(run.totalItems, 0)}</strong></div>
          <div class="kpi-card"><span>Created</span><strong class="text-ok">${formatNumber(run.itemsCreated, 0)}</strong></div>
          <div class="kpi-card"><span>Updated</span><strong>${formatNumber(run.itemsUpdated, 0)}</strong></div>
          <div class="kpi-card"><span>Skipped</span><strong>${formatNumber(run.itemsSkipped, 0)}</strong></div>
          <div class="kpi-card"><span>Warnings</span><strong class=${run.warningCount > 0 ? "text-warn" : ""}>${formatNumber(run.warningCount, 0)}</strong></div>
          <div class="kpi-card"><span>Errors</span><strong class=${run.errorCount > 0 ? "text-err" : ""}>${formatNumber(run.errorCount, 0)}</strong></div>
        </div>

        ${run.errorMessage ? html`<div class="alert-danger" role="alert">${run.errorMessage}</div>` : nothing}

        ${!isRunning
          ? html`
              <div class="post-run-actions">
                ${run.hasRedirectMap
                  ? html`
                      <uui-button label="Download 301 Redirect Map CSV" look="secondary" @click=${() => this._downloadArtifact("redirects")}>
                        Download 301 Redirects CSV
                      </uui-button>
                    `
                  : nothing}
                ${run.hasErrorReport
                  ? html`
                      <uui-button label="Download Error Report CSV" look="secondary" @click=${() => this._downloadArtifact("errors")}>
                        Download Error Report CSV
                      </uui-button>
                    `
                  : nothing}
                <uui-button label="View Run History" look="secondary" @click=${() => this.#studioContext?.navigateToView("history")}>
                  View Full History
                </uui-button>
                ${nextEntity !== null
                  ? html`
                      <uui-button
                        label="Continue to next migration step"
                        look="primary"
                        color="positive"
                        @click=${() => this._startNewImport(nextEntity)}>
                        Next Step: Import ${getEntityLabel(nextEntity)} &rarr;
                      </uui-button>
                    `
                  : html`
                      <uui-button label="Return to Migration Hub" look="primary" color="positive" @click=${() => this.#studioContext?.navigateToView("migration")}>
                        Back to Store Migration Hub
                      </uui-button>
                    `}
              </div>
            `
          : nothing}
      </uui-box>
    `;
  }

  static override readonly styles = css`
    :host {
      display: block;
    }

    .workbench-page {
      padding: var(--uui-size-layout-1);
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-5);
      max-width: 1440px;
    }

    .stepper {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
      flex-wrap: wrap;
      padding: var(--uui-size-space-3);
      border: 1px solid var(--uui-color-border);
      border-radius: var(--uui-border-radius);
      background: var(--uui-color-surface);
    }

    .step-pill {
      padding: 6px 12px;
      border-radius: 16px;
      border: 1px solid var(--uui-color-border);
      background: var(--uui-color-surface-alt);
      color: var(--uui-color-text);
      font: inherit;
      font-size: var(--uui-type-small-size);
      font-weight: 600;
      cursor: pointer;
    }

    .step-pill:disabled {
      opacity: 0.45;
      cursor: not-allowed;
    }

    .step-pill.active {
      background: var(--uui-color-selected);
      color: var(--uui-color-selected-contrast);
      border-color: var(--uui-color-selected);
    }

    .step-pill.completed {
      border-color: var(--uui-color-positive);
    }

    .stepper-right {
      margin-left: auto;
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
    }

    .file-chip {
      font-size: var(--uui-type-small-size);
      color: var(--uui-color-text-alt);
      max-width: 240px;
      overflow: hidden;
      text-overflow: ellipsis;
      white-space: nowrap;
    }

    .upload-controls,
    .options-grid {
      display: grid;
      grid-template-columns: repeat(auto-fit, minmax(240px, 1fr));
      gap: var(--uui-size-space-4);
      margin-bottom: var(--uui-size-space-4);
    }

    .control-group {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-1);
    }

    .toggle-group {
      grid-column: 1 / -1;
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-2);
      padding-top: var(--uui-size-space-2);
    }

    .native-select {
      width: 100%;
      padding: 7px 10px;
      border: 1px solid var(--uui-color-border-standalone);
      border-radius: var(--uui-border-radius);
      background: var(--uui-color-surface);
      color: var(--uui-color-text);
      font: inherit;
    }

    .dropzone {
      border: 2px dashed var(--uui-color-border-standalone);
      border-radius: var(--uui-border-radius);
      padding: var(--uui-size-space-6);
      text-align: center;
      background: var(--uui-color-surface-alt);
      display: flex;
      flex-direction: column;
      align-items: center;
      gap: var(--uui-size-space-2);
    }

    .dropzone.drag-over {
      border-color: var(--uui-color-positive);
      background: var(--uui-color-surface);
    }

    .drop-icon {
      font-size: 2rem;
      color: var(--uui-color-interactive);
    }

    .health-grid,
    .kpi-strip {
      display: grid;
      grid-template-columns: repeat(auto-fit, minmax(170px, 1fr));
      gap: var(--uui-size-space-3);
      margin-bottom: var(--uui-size-space-4);
    }

    .health-stat,
    .kpi-card {
      padding: var(--uui-size-space-3);
      border: 1px solid var(--uui-color-border);
      border-radius: var(--uui-border-radius);
      background: var(--uui-color-surface-alt);
      display: flex;
      flex-direction: column;
      gap: 4px;
    }

    .health-stat span,
    .kpi-card span {
      font-size: var(--uui-type-small-size);
      color: var(--uui-color-text-alt);
    }

    .kpi-card strong {
      font-size: 1.3rem;
    }

    .suggestions-list,
    .issue-groups {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-2);
      margin-top: var(--uui-size-space-3);
    }

    .suggestion-row,
    .issue-group-row {
      display: flex;
      align-items: center;
      justify-content: space-between;
      gap: var(--uui-size-space-3);
      padding: var(--uui-size-space-3);
      border: 1px solid var(--uui-color-border);
      border-radius: var(--uui-border-radius);
      background: var(--uui-color-surface);
      flex-wrap: wrap;
    }

    .issue-group-info {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
      flex-wrap: wrap;
      flex: 1;
    }

    .mapping-summary-bar,
    .grid-toolbar {
      display: flex;
      justify-content: space-between;
      align-items: center;
      gap: var(--uui-size-space-3);
      flex-wrap: wrap;
      margin-bottom: var(--uui-size-space-3);
    }

    .summary-pills,
    .filter-pills,
    .preset-controls,
    .grid-search-actions,
    .sample-pills {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
      flex-wrap: wrap;
    }

    .chip {
      padding: 4px 10px;
      border-radius: 12px;
      border: 1px solid var(--uui-color-border);
      background: var(--uui-color-surface-alt);
      font-size: var(--uui-type-small-size);
    }

    .chip-ok {
      border-color: var(--uui-color-positive);
    }

    .chip-danger {
      border-color: var(--uui-color-danger);
      color: var(--uui-color-danger);
    }

    .sample-pill {
      padding: 2px 7px;
      border-radius: 4px;
      background: var(--uui-color-surface-alt);
      border: 1px solid var(--uui-color-border);
      font-size: 12px;
      max-width: 180px;
      overflow: hidden;
      text-overflow: ellipsis;
      white-space: nowrap;
    }

    .table-wrap {
      overflow-x: auto;
    }

    .clean-table {
      width: 100%;
      border-collapse: collapse;
      font-size: var(--uui-type-small-size);
    }

    .clean-table th,
    .clean-table td {
      padding: 8px 10px;
      text-align: left;
      border-bottom: 1px solid var(--uui-color-border);
      vertical-align: middle;
    }

    .clean-table th {
      background: var(--uui-color-surface-alt);
      font-weight: 600;
      white-space: nowrap;
    }

    .grid-cell {
      padding: 4px !important;
      min-width: 130px;
    }

    .cell-input {
      width: 100%;
      box-sizing: border-box;
      padding: 5px 6px;
      border: 1px solid transparent;
      border-radius: 3px;
      background: transparent;
      color: var(--uui-color-text);
      font: inherit;
    }

    .cell-input:focus {
      border-color: var(--uui-color-interactive);
      background: var(--uui-color-surface);
      outline: none;
    }

    .cell-err {
      background: rgba(212, 32, 84, 0.12);
    }

    .cell-warn {
      background: rgba(138, 101, 0, 0.12);
    }

    .row-num-cell {
      font-weight: 600;
      color: var(--uui-color-text-alt);
      width: 52px;
    }

    .location-map {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-2);
      padding-top: var(--uui-size-space-3);
      border-top: 1px solid var(--uui-color-border);
    }

    .location-row {
      display: grid;
      grid-template-columns: 1fr 1fr;
      gap: var(--uui-size-space-3);
      align-items: center;
    }

    .safety-box {
      margin-top: var(--uui-size-space-4);
      padding: var(--uui-size-space-4);
      border-radius: var(--uui-border-radius);
      background: var(--uui-color-surface-alt);
      border-left: 4px solid var(--uui-color-positive);
    }

    .safety-box ul {
      margin: 8px 0 0 0;
      padding-left: 1.25rem;
      line-height: 1.5;
      font-size: var(--uui-type-small-size);
    }

    .ok-banner {
      padding: var(--uui-size-space-3);
      border-radius: var(--uui-border-radius);
      background: var(--uui-color-surface-alt);
      border-left: 3px solid var(--uui-color-positive);
      margin: var(--uui-size-space-3) 0 0 0;
    }

    .warn-banner {
      padding: var(--uui-size-space-3);
      border-radius: var(--uui-border-radius);
      background: #8a6500;
      color: #ffffff;
      margin: var(--uui-size-space-3) 0;
      font-size: var(--uui-type-small-size);
    }

    .alert-danger {
      padding: var(--uui-size-space-3);
      border-radius: var(--uui-border-radius);
      background: var(--uui-color-danger-standalone);
      color: var(--uui-color-danger-contrast);
      font-size: var(--uui-type-small-size);
    }

    .live-head {
      display: flex;
      justify-content: space-between;
      align-items: flex-start;
      gap: var(--uui-size-space-3);
      flex-wrap: wrap;
      margin-bottom: var(--uui-size-space-3);
    }

    .live-actions,
    .post-run-actions {
      display: flex;
      gap: var(--uui-size-space-2);
      flex-wrap: wrap;
    }

    .post-run-actions {
      margin-top: var(--uui-size-space-4);
      justify-content: flex-end;
    }

    .progress-bar-track {
      height: 10px;
      border-radius: 5px;
      background: var(--uui-color-surface-emphasis);
      overflow: hidden;
      margin-bottom: var(--uui-size-space-4);
    }

    .progress-bar-fill {
      height: 100%;
      background: var(--uui-color-interactive);
      transition: width 250ms ease;
    }

    .progress-bar-fill.positive {
      background: var(--uui-color-positive);
    }

    .progress-bar-fill.warning {
      background: #8a6500;
    }

    .progress-bar-fill.danger {
      background: var(--uui-color-danger);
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

    .text-ok {
      color: var(--uui-color-positive);
    }

    .text-warn {
      color: var(--merchello-color-warning-status-background, #8a6500);
    }

    .text-err {
      color: var(--uui-color-danger);
    }

    .muted {
      color: var(--uui-color-text-alt);
      font-size: var(--uui-type-small-size);
    }

    .meta-line {
      font-size: var(--uui-type-small-size);
      margin: 0 0 var(--uui-size-space-3) 0;
    }

    .sticky-col {
      position: sticky;
      left: 0;
      z-index: 2;
      background: var(--uui-color-surface);
      border-right: 1px solid var(--uui-color-border);
    }

    .step-footer {
      display: flex;
      justify-content: space-between;
      align-items: center;
      gap: var(--uui-size-space-3);
      flex-wrap: wrap;
      margin-top: var(--uui-size-space-4);
      padding-top: var(--uui-size-space-3);
      border-top: 1px solid var(--uui-color-border);
    }

    .step-footer-right {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-3);
      flex-wrap: wrap;
    }

    .pending-edits-note {
      font-size: var(--uui-type-small-size);
      color: var(--merchello-color-warning-status-background, #8a6500);
      font-weight: 500;
    }

    .pager {
      display: flex;
      justify-content: center;
      align-items: center;
      gap: var(--uui-size-space-3);
      margin-top: var(--uui-size-space-3);
    }

    .state-box {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-3);
      padding: var(--uui-size-space-4);
    }
  `;
}

export default MerchelloDataSyncImportWorkbenchElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-data-sync-import-workbench": MerchelloDataSyncImportWorkbenchElement;
  }
}
