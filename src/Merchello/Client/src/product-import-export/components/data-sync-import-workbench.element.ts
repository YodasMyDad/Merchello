import { LitElement, css, html, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, query, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import { MerchelloApi } from "@api/merchello-api.js";
import { merchelloTableStyles } from "@shared/styles/table.styles.js";
import { formatCurrency, formatNumber, formatTaxRate } from "@shared/utils/formatting.js";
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
  DataSyncRemovalKind,
  DataSyncRunStatus,
  DataSyncSessionStatus,
  DataSyncTaxPriceMode,
  DataSyncUpdateMode,
  DataSyncUrlMode,
  type DataSyncCellOverrideDto,
  type DataSyncColumnMappingDto,
  type DataSyncDryRunPreviewDto,
  type DataSyncGridPageDto,
  type DataSyncImportOptionsDto,
  type DataSyncMappingPresetDto,
  type DataSyncRunDto,
  type DataSyncSessionDto,
  type DataSyncRecordsToRemoveDto,
  type DataSyncValuesToClearDto,
} from "@product-import-export/types/data-sync.types.js";
import {
  canImportDataSyncEntity,
  canRevertDataSyncEntity,
  computeMappingStats,
  formatFileSize,
  getEntityLabel,
  getFirstPermittedImportEntity,
  getNextPermittedMigrationEntity,
  hasChangesOfOthers,
  triggerBlobDownload,
} from "@product-import-export/utils/data-sync-helpers.js";
import { MerchelloPermissionsController } from "@permissions/controllers/permissions.controller.js";
import { MERCHELLO_STORE_CHANGED_EVENT } from "@stores/services/active-store.store.js";
import { localizeStatusLabel, localizeTerm } from "@localization/utils/localize.js";

type WorkbenchStep = 1 | 2 | 3 | 4 | 5;

/** Consecutive failed status polls tolerated before polling gives up (transient 5xx / network blips). */
const MAX_CONSECUTIVE_POLL_FAILURES = 5;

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
  /** The preview whose cleared values were confirmed. A new preview has to be confirmed again. */
  @state() private _confirmedPreview: DataSyncDryRunPreviewDto | null = null;
  @state() private _isReverting = false;
  @state() private _confirmRevert = false;
  @state() private _errorMessage: string | null = null;

  @query("#csv-file-input")
  private _fileInput?: HTMLInputElement;

  #studioContext?: MerchelloProductImportExportWorkspaceContext;
  #notificationContext?: UmbNotificationContext;
  #pollTimer?: ReturnType<typeof setInterval>;
  #pollRunId?: string;
  #pollFailureCount = 0;
  #isConnected = false;
  #loadGeneration = 0;
  #userSelectedEntity = false;

  #handleStoreChanged = (): void => {
    if (!this.#isConnected) return;
    this.#loadGeneration++;
    this._resetSessionState();
    this._presets = [];
    this._warehouses = [];
    this._taxGroups = [];
    void this._loadReferenceData();
  };

  private _resetSessionState(): void {
    this._stopPolling();
    this._session = null;
    this._activeRun = null;
    this._gridPage = null;
    this._gridPageNum = 1;
    this._pendingCellEdits = new Map();
    this._confirmRevert = false;
    this._errorMessage = null;
    this._step = 1;
  }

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
          this._entityType = this._canImport(entity)
            ? entity
            : (getFirstPermittedImportEntity(this.#permissions) ?? entity);
        }
      });

      this.observe(ctx.activeSession, (session) => {
        if (!session) {
          if (this._session || this._activeRun) {
            this._resetSessionState();
          }
          return;
        }
        if (session.id !== this._session?.id) {
          this._stopPolling();
          this._session = session;
          this._activeRun = null;
          this._gridPage = null;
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
    this._ensurePermittedEntity();
    window.addEventListener(MERCHELLO_STORE_CHANGED_EVENT, this.#handleStoreChanged);
    this._loadReferenceData();
    void this._loadDeepLinkedSession();
  }

  protected override willUpdate(changedProperties: Map<PropertyKey, unknown>): void {
    super.willUpdate(changedProperties);
    this._ensurePermittedEntity();
  }

  private _ensurePermittedEntity(): void {
    if (this._session || this.#userSelectedEntity || this._canImport(this._entityType)) {
      return;
    }
    const firstPermitted = getFirstPermittedImportEntity(this.#permissions);
    if (firstPermitted !== null) {
      this._entityType = firstPermitted;
    }
  }

  private async _loadDeepLinkedSession(): Promise<void> {
    const params = new URLSearchParams(window.location.search);
    const sessionId = params.get("sessionId")?.trim();
    if (!sessionId || this._session?.id === sessionId) return;

    const generation = this.#loadGeneration;
    const { data, error } = await MerchelloApi.getDataSyncSession(sessionId);
    if (!this.#isConnected || generation !== this.#loadGeneration) return;

    if (error || !data) {
      this._errorMessage =
        error?.message ?? localizeTerm(this, "merchelloImportExport_failedToLoadStagedSession", "Failed to load staged import session.");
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

  private async _loadReferenceData(): Promise<void> {
    const generation = this.#loadGeneration;
    const [whRes, taxRes] = await Promise.all([
      MerchelloApi.getWarehousesList(),
      MerchelloApi.getTaxGroups(),
    ]);
    if (!this.#isConnected || generation !== this.#loadGeneration) return;
    this._warehouses = whRes.data ?? [];
    this._taxGroups = taxRes.data ?? [];
  }

  private async _loadPresets(entityType: DataSyncEntityType): Promise<void> {
    const generation = this.#loadGeneration;
    const { data } = await MerchelloApi.getDataSyncPresets(entityType);
    if (!this.#isConnected || generation !== this.#loadGeneration) return;
    this._presets = data ?? [];
  }

  private _notify(type: "positive" | "warning" | "danger", headline: string, message: string): void {
    this.#notificationContext?.peek(type, { data: { headline, message } });
  }

  private async _handleFileSelected(file: File | null): Promise<void> {
    if (!file || !this._canImport(this._entityType)) return;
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
      this._errorMessage =
        error?.message ?? localizeTerm(this, "merchelloImportExport_failedToUploadCsv", "Failed to upload and inspect CSV file.");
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
      localizeTerm(this, "merchelloImportExport_fileInspectedHeadline", "File inspected"),
      localizeTerm(
        this,
        "merchelloImportExport_fileInspectedMessage",
        "Detected %0% (%1% rows · %2%).",
        getEntityLabel(data.entityType),
        formatNumber(data.totalRows, 0),
        data.fileHealth.detectedEncoding,
      )
    );
  }

  private _handleDrop(event: DragEvent): void {
    event.preventDefault();
    this._isDragOver = false;
    if (!this._canImport(this._entityType)) return;
    const file = event.dataTransfer?.files?.[0] ?? null;
    this._handleFileSelected(file);
  }

  private async _applyAutoFix(code: string): Promise<void> {
    if (!this._session || !this._canImport(this._session.entityType)) return;
    this._isUpdatingSession = true;
    this._errorMessage = null;

    const { data, error } = await MerchelloApi.applyDataSyncAutoFix(this._session.id, code);
    if (!this.#isConnected) return;
    this._isUpdatingSession = false;

    if (error || !data) {
      this._errorMessage =
        error?.message ?? localizeTerm(this, "merchelloImportExport_failedToApplyAutoFix", "Failed to apply auto-fix.");
      return;
    }

    this._showSession(data, { isOptionsChanged: true });
    this._notify(
      "positive",
      localizeTerm(this, "merchelloImportExport_autoFixAppliedHeadline", "Auto-fix applied"),
      localizeTerm(this, "merchelloImportExport_autoFixAppliedMessage", "File re-validated with updated data."),
    );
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
    if (!this._session || !this._canImport(patch.entityType ?? this._session.entityType)) return;
    this._isUpdatingSession = true;
    this._errorMessage = null;

    const { data, error } = await MerchelloApi.updateDataSyncSession(this._session.id, patch);
    if (!this.#isConnected) return;
    this._isUpdatingSession = false;

    if (error || !data) {
      this._errorMessage =
        error?.message ?? localizeTerm(this, "merchelloImportExport_failedToUpdateSession", "Failed to update session configuration.");
      return;
    }

    this._showSession(data, {
      isMappingChanged: patch.columnMappings !== undefined,
      isOptionsChanged: patch.options !== undefined,
      isSourceChanged: patch.entityType !== undefined || patch.sourceAdapterAlias !== undefined,
    });
    this._entityType = data.entityType;
    this._adapterAlias = data.sourceAdapterAlias;
    if (patch.entityType !== undefined) {
      await this._loadPresets(data.entityType);
    }
    if (this._step === 3) {
      await this._loadGrid();
    }
  }

  /** Shows the session that the server returned after an action, and says so when someone else changed it as well. */
  private _showSession(session: DataSyncSessionDto, sent: Parameters<typeof hasChangesOfOthers>[2] = {}): void {
    if (this._session?.id === session.id && hasChangesOfOthers(this._session, session, sent)) {
      this._errorMessage = this._getChangedByOthersMessage();
    }
    this._session = session;
  }

  private _getChangedByOthersMessage(): string {
    return localizeTerm(
      this,
      "merchelloImportExport_importChangedByOthers",
      "Someone else changed this import, for example a colleague or an AI assistant. Check the values again before you start it.",
    );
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
    if (!this._session || !this._presetName.trim() || !this._canImport(this._session.entityType)) return;
    const { data, error } = await MerchelloApi.saveDataSyncPreset({
      name: this._presetName.trim(),
      entityType: this._session.entityType,
      sourceAdapterAlias: this._session.sourceAdapterAlias,
      columnMappings: this._session.columnMappings,
      options: this._session.options,
    });
    if (!this.#isConnected) return;
    if (error || !data) {
      this._notify(
        "danger",
        localizeTerm(this, "merchelloImportExport_savePresetFailedHeadline", "Save preset failed"),
        error?.message ?? localizeTerm(this, "merchelloImportExport_unableToSavePreset", "Unable to save preset."),
      );
      return;
    }

    this._presetName = "";
    this._notify(
      "positive",
      localizeTerm(this, "merchelloImportExport_presetSavedHeadline", "Preset saved"),
      localizeTerm(this, "merchelloImportExport_presetSavedMessage", 'Saved mapping preset "%0%".', data.name),
    );
    await this._loadPresets(this._session.entityType);
  }

  private async _applyPreset(presetId: string): Promise<void> {
    const preset = this._presets.find((p) => p.id === presetId);
    if (!preset || !this._session || !this._canImport(this._session.entityType)) return;
    await this._updateSession({
      sourceAdapterAlias: preset.sourceAdapterAlias,
      columnMappings: preset.columnMappings,
      options: preset.options ?? this._session.options,
    });
    this._notify(
      "positive",
      localizeTerm(this, "merchelloImportExport_presetLoadedHeadline", "Preset loaded"),
      localizeTerm(this, "merchelloImportExport_presetLoadedMessage", 'Applied preset "%0%".', preset.name),
    );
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
    if (!this._session || this._pendingCellEdits.size === 0 || !this._canImport(this._session.entityType)) return;
    this._isUpdatingSession = true;
    const overrides = Array.from(this._pendingCellEdits.values());
    const { data, error } = await MerchelloApi.patchDataSyncCells(this._session.id, { overrides });
    if (!this.#isConnected) return;
    this._isUpdatingSession = false;

    if (error || !data) {
      this._errorMessage = error?.message ?? localizeTerm(this, "merchelloImportExport_failedToSaveCellEdits", "Failed to save cell edits.");
      return;
    }

    this._errorMessage = null;
    this._showSession(data, { cells: overrides });
    this._pendingCellEdits = new Map();
    this._notify(
      "positive",
      localizeTerm(this, "merchelloImportExport_editsAppliedHeadline", "Edits applied"),
      overrides.length === 1
        ? localizeTerm(this, "merchelloImportExport_editsAppliedSingular", "Saved %0% cell edit and re-validated.", overrides.length)
        : localizeTerm(this, "merchelloImportExport_editsAppliedPlural", "Saved %0% cell edits and re-validated.", overrides.length),
    );
    await this._loadGrid();
  }

  private async _commitImport(): Promise<void> {
    if (!this._session || !this._canImport(this._session.entityType)) return;
    this._isCommitting = true;
    this._errorMessage = null;

    const sessionId = this._session.id;
    const clearBlankValues = this._isClearConfirmed(this._session);
    const clearFingerprint = clearBlankValues ? this._session.dryRunPreview?.clearFingerprint ?? null : null;
    const { data, error, statusCode } = await MerchelloApi.commitDataSyncSession(sessionId, {
      clearBlankValues,
      clearFingerprint,
      sessionFingerprint: this._session.fingerprint || null,
    });
    if (!this.#isConnected) return;

    if (error || !data) {
      this._errorMessage = error?.message ?? localizeTerm(this, "merchelloImportExport_couldNotStartImport", "Could not start import run.");
      if (clearBlankValues || statusCode === 409) {
        // The import is refused when this screen is out of date: show the session as it is now, to be checked again
        const { data: session } = await MerchelloApi.getDataSyncSession(sessionId);
        if (session && this.#isConnected && this._session?.id === sessionId) {
          if (statusCode === 409 && session.status !== DataSyncSessionStatus.Committed) {
            this._errorMessage = this._getChangedByOthersMessage();
          }
          this._session = session;
        }
      }
      this._isCommitting = false;
      // The message is at the start of the page, and the button that was clicked at its end
      await this.updateComplete;
      this.shadowRoot?.querySelector(".alert-danger")?.scrollIntoView({ block: "center" });
      return;
    }

    this._isCommitting = false;

    this._activeRun = data;
    this.#studioContext?.setActiveRun(data);
    this._step = 5;
    this._startPolling(data.id);
  }

  private _startPolling(runId: string): void {
    this._stopPolling();
    this.#pollFailureCount = 0;
    this.#pollRunId = runId;
    this.#pollTimer = setInterval(() => {
      this._refreshRunDetails(runId);
    }, 1500);
  }

  private async _refreshRunDetails(runId: string): Promise<void> {
    const generation = this.#loadGeneration;
    const { data, error, statusCode } = await MerchelloApi.getDataSyncRun(runId);
    // Disconnecting and store switches stop polling themselves.
    if (!this.#isConnected || generation !== this.#loadGeneration) return;

    if (this._activeRun?.id !== runId) {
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
    this._activeRun = data;
    if (data.status !== DataSyncRunStatus.Queued && data.status !== DataSyncRunStatus.Running) {
      this._stopPolling();
    }
  }

  #permissions = new MerchelloPermissionsController(this);

  private _canImport(entityType: DataSyncEntityType): boolean {
    return canImportDataSyncEntity(this.#permissions, entityType);
  }

  private _canRevert(entityType: DataSyncEntityType): boolean {
    return canRevertDataSyncEntity(this.#permissions, entityType);
  }

  private async _cancelActiveRun(): Promise<void> {
    if (!this._activeRun || !this._canImport(this._activeRun.entityType)) return;
    const { data, error } = await MerchelloApi.cancelDataSyncRun(this._activeRun.id);
    if (!this.#isConnected) return;
    if (error) {
      this._notify("danger", localizeTerm(this, "merchelloImportExport_cancelFailedHeadline", "Cancel failed"), error.message);
      return;
    }
    if (data) this._activeRun = data;
  }

  private async _revertActiveRun(): Promise<void> {
    if (!this._activeRun || !this._canRevert(this._activeRun.entityType)) return;
    this._isReverting = true;
    this._confirmRevert = false;
    const { data, error } = await MerchelloApi.revertDataSyncRun(this._activeRun.id);
    if (!this.#isConnected) return;
    this._isReverting = false;

    if (error || !data) {
      this._notify(
        "danger",
        localizeTerm(this, "merchelloImportExport_revertFailedHeadline", "Revert failed"),
        error?.message ?? localizeTerm(this, "merchelloImportExport_unableToRevertRun", "Unable to revert run."),
      );
      return;
    }

    this._activeRun = data;
    this._notify(
      "positive",
      localizeTerm(this, "merchelloImportExport_runRevertedHeadline", "Run reverted"),
      data.stageMessage ?? localizeTerm(this, "merchelloImportExport_runRevertedShortMessage", "Imported records were reverted."),
    );
  }

  private async _downloadArtifact(kind: "errors" | "redirects"): Promise<void> {
    if (!this._activeRun) return;
    const { blob, fileName, error } = await MerchelloApi.downloadDataSyncArtifact(this._activeRun.id, kind);
    if (!this.#isConnected) return;
    if (error || !blob) {
      this._notify(
        "danger",
        localizeTerm(this, "merchelloImportExport_downloadFailedHeadline", "Download failed"),
        error?.message ?? localizeTerm(this, "merchelloImportExport_artifactUnavailable", "Artifact unavailable."),
      );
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

  private _getConfidenceLabel(confidence: string): string {
    switch (confidence.toLowerCase()) {
      case "exact":
        return localizeTerm(this, "merchelloImportExport_confidenceExact", "exact");
      case "suggested":
        return localizeTerm(this, "merchelloImportExport_confidenceSuggested", "suggested");
      case "manual":
        return localizeTerm(this, "merchelloImportExport_confidenceManual", "manual");
      default:
        return confidence;
    }
  }

  override render() {
    const steps: Array<{ num: WorkbenchStep; label: string }> = [
      { num: 1, label: localizeTerm(this, "merchelloImportExport_wbStep1", "1. Upload & Hygiene") },
      { num: 2, label: localizeTerm(this, "merchelloImportExport_wbStep2", "2. Column Mapping") },
      { num: 3, label: localizeTerm(this, "merchelloImportExport_wbStep3", "3. Options & Repair") },
      { num: 4, label: localizeTerm(this, "merchelloImportExport_wbStep4", "4. Dry-Run Diff") },
      { num: 5, label: localizeTerm(this, "merchelloImportExport_wbStep5", "5. Run & Verify") },
    ];

    return html`
      <div class="workbench-page">
        <div
          class="stepper"
          role="navigation"
          aria-label=${localizeTerm(this, "merchelloImportExport_workflowStepsAria", "Import workflow steps")}>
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
                  <uui-button
                    label=${localizeTerm(this, "merchelloImportExport_startOverNewFileAria", "Start over with a new file")}
                    look="outline"
                    compact
                    @click=${() => this._startNewImport()}>
                    ${localizeTerm(this, "merchelloImportExport_newFileButton", "New file")}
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

    const canImportSelected = this._canImport(this._entityType);

    const entitySelectOptions = [
      {
        name: localizeTerm(this, "merchelloImportExport_stepProductsTitle", "Products & Media"),
        value: String(DataSyncEntityType.Products),
        selected: this._entityType === DataSyncEntityType.Products,
        disabled: !this._canImport(DataSyncEntityType.Products),
      },
      {
        name: localizeTerm(this, "merchelloImportExport_stepInventoryTitle", "Warehouse Inventory"),
        value: String(DataSyncEntityType.Inventory),
        selected: this._entityType === DataSyncEntityType.Inventory,
        disabled: !this._canImport(DataSyncEntityType.Inventory),
      },
      {
        name: localizeTerm(this, "merchelloImportExport_stepCustomersTitle", "Customers & Addresses"),
        value: String(DataSyncEntityType.Customers),
        selected: this._entityType === DataSyncEntityType.Customers,
        disabled: !this._canImport(DataSyncEntityType.Customers),
      },
      {
        name: localizeTerm(this, "merchelloImportExport_stepOrdersTitle", "Historical Orders"),
        value: String(DataSyncEntityType.Orders),
        selected: this._entityType === DataSyncEntityType.Orders,
        disabled: !this._canImport(DataSyncEntityType.Orders),
      },
      {
        name: localizeTerm(this, "merchelloImportExport_stepShippingTitle", "Shipping Profiles & Rates"),
        value: String(DataSyncEntityType.Shipping),
        selected: this._entityType === DataSyncEntityType.Shipping,
        disabled: !this._canImport(DataSyncEntityType.Shipping),
      },
      {
        name: localizeTerm(this, "merchelloImportExport_stepReviewsTitle", "Product Reviews"),
        value: String(DataSyncEntityType.Reviews),
        selected: this._entityType === DataSyncEntityType.Reviews,
        disabled: !this._canImport(DataSyncEntityType.Reviews),
      },
    ];

    const adapterSelectOptions = [
      { name: localizeTerm(this, "merchelloImportExport_adapterAutoDetect", "Auto-detect (Recommended)"), value: "", selected: this._adapterAlias === "" },
      { name: localizeTerm(this, "merchelloImportExport_adapterShopifyCsv", "Shopify CSV (2025/2026 Native)"), value: "shopify-csv", selected: this._adapterAlias === "shopify-csv" },
      { name: localizeTerm(this, "merchelloImportExport_adapterReviewsCsv", "Reviews CSV (Judge.me / REVIEWS.io / Feefo / Trustpilot)"), value: "reviews-csv", selected: this._adapterAlias === "reviews-csv" },
      { name: localizeTerm(this, "merchelloImportExport_adapterMerchelloCsv", "Merchello Extended CSV"), value: "merchello-extended-csv", selected: this._adapterAlias === "merchello-extended-csv" },
      { name: localizeTerm(this, "merchelloImportExport_adapterGenericCsv", "Generic / Custom CSV"), value: "generic-csv", selected: this._adapterAlias === "generic-csv" },
    ];

    return html`
      <uui-box headline=${localizeTerm(this, "merchelloImportExport_step1Headline", "Step 1: Upload CSV / TSV & Pre-Flight File Health")}>
        <div class="upload-controls">
          <div class="control-group">
            <uui-label for="wb-entity">${localizeTerm(this, "merchelloImportExport_entityTypeLabel", "Entity type")}</uui-label>
            <uui-select
              id="wb-entity"
              label=${localizeTerm(this, "merchelloImportExport_selectEntityTypeAria", "Select import entity type")}
              .options=${entitySelectOptions}
              @change=${(e: Event) => {
                const next = Number((e.target as HTMLSelectElement).value) as DataSyncEntityType;
                this.#userSelectedEntity = true;
                this._entityType = next;
                if (this._session) {
                  this._updateSession({ entityType: next });
                }
              }}>
            </uui-select>
          </div>

          <div class="control-group">
            <uui-label for="wb-adapter">${localizeTerm(this, "merchelloImportExport_sourceFormatLabel", "Source format")}</uui-label>
            <uui-select
              id="wb-adapter"
              label=${localizeTerm(this, "merchelloImportExport_selectSourceAdapterAria", "Select source CSV adapter")}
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
          class="dropzone ${this._isDragOver ? "drag-over" : ""} ${!canImportSelected ? "disabled" : ""}"
          aria-disabled=${!canImportSelected ? "true" : "false"}
          @dragover=${(e: DragEvent) => {
            e.preventDefault();
            if (canImportSelected) {
              this._isDragOver = true;
            }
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
            ?disabled=${!canImportSelected}
            @change=${(e: Event) => {
              const input = e.target as HTMLInputElement;
              this._handleFileSelected(input.files?.[0] ?? null);
              input.value = "";
            }} />
          ${this._isUploading
            ? html`<uui-loader></uui-loader><p>
                ${localizeTerm(
                  this,
                  "merchelloImportExport_analysingFileMessage",
                  "Analysing encoding, delimiters, mojibake, and headers...",
                )}
              </p>`
            : html`
                <uui-icon name=${canImportSelected ? "icon-page-up" : "icon-lock"} class="drop-icon"></uui-icon>
                <p><strong>${localizeTerm(this, "merchelloImportExport_dropzoneTitle", "Drag & drop your CSV or TSV file here")}</strong></p>
                <p class="muted">
                  ${canImportSelected
                    ? localizeTerm(
                        this,
                        "merchelloImportExport_dropzoneHint",
                        "Supports Shopify 2025/2026 exports, Merchello Extended CSV, or any spreadsheet up to 50 MB.",
                      )
                    : localizeTerm(
                        this,
                        "merchelloImportExport_importPermissionRequired",
                        "You do not have permission to import %0%.",
                        getEntityLabel(this._entityType),
                      )}
                </p>
                <uui-button
                  label=${localizeTerm(this, "merchelloImportExport_chooseCsvFileAria", "Choose CSV file")}
                  look="primary"
                  color="positive"
                  ?disabled=${!canImportSelected}
                  @click=${() => this._fileInput?.click()}>
                  ${localizeTerm(this, "merchelloImportExport_chooseFileButton", "Choose file")}
                </uui-button>
              `}
        </div>
      </uui-box>

      ${session && health
        ? html`
            <uui-box headline=${localizeTerm(this, "merchelloImportExport_fileHealthHeadline", "File Health & Encoding Inspector")}>
              <div class="health-grid">
                <div class="health-stat">
                  <span>${localizeTerm(this, "merchelloImportExport_statEncoding", "Encoding")}</span>
                  <strong>${health.detectedEncoding}</strong>
                </div>
                <div class="health-stat">
                  <span>${localizeTerm(this, "merchelloImportExport_statDelimiter", "Delimiter")}</span>
                  <strong>
                    ${health.detectedDelimiter === "\\t"
                      ? localizeTerm(this, "merchelloImportExport_delimiterTab", "Tab (TSV)")
                      : `"${health.detectedDelimiter}"`}
                  </strong>
                </div>
                <div class="health-stat">
                  <span>${localizeTerm(this, "merchelloImportExport_statRowsRecords", "Rows / Records")}</span>
                  <strong>
                    ${localizeTerm(
                      this,
                      "merchelloImportExport_rowsEntitiesCount",
                      "%0% rows · %1% %2%",
                      formatNumber(session.totalRows, 0),
                      formatNumber(session.distinctEntityCount, 0),
                      getEntityLabel(session.entityType).toLowerCase(),
                    )}
                  </strong>
                </div>
                <div class="health-stat">
                  <span>${localizeTerm(this, "merchelloImportExport_statFileSize", "File Size")}</span>
                  <strong>${formatFileSize(session.fileSizeBytes)}</strong>
                </div>
                <div class="health-stat">
                  <span>${localizeTerm(this, "merchelloImportExport_statMojibakeHits", "Mojibake Hits")}</span>
                  <strong class=${health.mojibakeHitCount > 0 ? "text-warn" : "text-ok"}>${formatNumber(health.mojibakeHitCount, 0)}</strong>
                </div>
                <div class="health-stat">
                  <span>${localizeTerm(this, "merchelloImportExport_statShopifyCdnImages", "Shopify CDN HTML Images")}</span>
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
                              ? html`<uui-tag color="positive" look="primary">
                                  ${localizeTerm(this, "merchelloImportExport_badgeApplied", "Applied")}
                                </uui-tag>`
                              : html`
                                  <uui-button
                                    label=${s.title}
                                    look="primary"
                                    compact
                                    ?disabled=${this._isUpdatingSession || !this._canImport(session.entityType)}
                                    @click=${() => this._applyAutoFix(s.code)}>
                                    ${localizeTerm(this, "merchelloImportExport_fixCountButton", "Fix (%0%)", formatNumber(s.affectedCount, 0))}
                                  </uui-button>
                                `}
                          </div>
                        `
                      )}
                    </div>
                  `
                : html`<p class="ok-banner">
                    ${localizeTerm(this, "merchelloImportExport_noEncodingIssuesBanner", "No encoding, quote, or mojibake issues detected.")}
                  </p>`}

              <div class="step-footer">
                <div></div>
                <uui-button
                  label=${localizeTerm(this, "merchelloImportExport_continueToMappingAria", "Continue to column mapping")}
                  look="primary"
                  color="positive"
                  @click=${() => this._goToStep(2)}>
                  ${localizeTerm(this, "merchelloImportExport_continueToMappingButton", "Continue to Column Mapping")} &rarr;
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
    const canImportSession = this._canImport(session.entityType);
    const stats = computeMappingStats(session.columnMappings, session.targetFields);

    // Group target fields for clean <optgroup> dropdowns
    const groups = new Map<string, typeof session.targetFields>();
    for (const f of session.targetFields) {
      const list = groups.get(f.group) ?? [];
      list.push(f);
      groups.set(f.group, list);
    }

    return html`
      <uui-box headline=${localizeTerm(this, "merchelloImportExport_step2Headline", "Step 2: Smart Column Mapping & Presets")}>
        <div class="mapping-summary-bar">
          <div class="summary-pills">
            <span class="chip">
              ${localizeTerm(this, "merchelloImportExport_chipMappedPrefix", "Mapped:")}
              <strong>${stats.mappedColumns}</strong> / ${stats.totalColumns}
            </span>
            <span class="chip">
              ${localizeTerm(this, "merchelloImportExport_chipExactMatchesPrefix", "Exact Matches:")}
              <strong>${stats.exactMatches}</strong>
            </span>
            <span class="chip ${stats.missingRequiredLabels.length > 0 ? "chip-danger" : "chip-ok"}">
              ${localizeTerm(this, "merchelloImportExport_chipRequiredFieldsPrefix", "Required Fields:")}
              <strong>${stats.requiredMapped}</strong> / ${stats.requiredTotal}
            </span>
          </div>

          <div class="preset-controls">
            ${this._presets.length > 0
              ? html`
                  <select
                    class="native-select"
                    aria-label=${localizeTerm(this, "merchelloImportExport_loadPresetAria", "Load saved mapping preset")}
                    ?disabled=${this._isUpdatingSession || !canImportSession}
                    @change=${(e: Event) => {
                      const val = (e.target as HTMLSelectElement).value;
                      if (val) this._applyPreset(val);
                    }}>
                    <option value="">${localizeTerm(this, "merchelloImportExport_loadPresetOption", "Load preset...")}</option>
                    ${this._presets.map((p) => html`<option value=${p.id}>${p.name}</option>`)}
                  </select>
                `
              : nothing}
            <uui-input
              label=${localizeTerm(this, "merchelloImportExport_newPresetNameAria", "New preset name")}
              placeholder=${localizeTerm(this, "merchelloImportExport_presetNamePlaceholder", "Preset name...")}
              .value=${this._presetName}
              ?disabled=${!canImportSession}
              @input=${(e: Event) => {
                this._presetName = (e.target as HTMLInputElement).value;
              }}>
            </uui-input>
            <uui-button
              label=${localizeTerm(this, "merchelloImportExport_savePresetAria", "Save current mapping preset")}
              look="secondary"
              ?disabled=${!this._presetName.trim() || !canImportSession}
              @click=${this._savePreset}>
              ${localizeTerm(this, "merchelloImportExport_savePresetButton", "Save preset")}
            </uui-button>
          </div>
        </div>

        ${stats.missingRequiredLabels.length > 0
          ? html`
              <div class="alert-danger" role="alert">
                ${localizeTerm(
                  this,
                  "merchelloImportExport_missingRequiredMappings",
                  "Missing required field mapping(s): %0%",
                  stats.missingRequiredLabels.join(", "),
                )}
              </div>
            `
          : nothing}

        <div class="table-container">
          <uui-table class="merchello-table">
            <uui-table-head>
              <uui-table-head-cell>${localizeTerm(this, "merchelloImportExport_columnCsvHeader", "CSV Column Header")}</uui-table-head-cell>
              <uui-table-head-cell>${localizeTerm(this, "merchelloImportExport_columnSampleValues", "Sample Values")}</uui-table-head-cell>
              <uui-table-head-cell>${localizeTerm(this, "merchelloImportExport_columnMatch", "Match")}</uui-table-head-cell>
              <uui-table-head-cell>${localizeTerm(this, "merchelloImportExport_columnTargetField", "Merchello Target Field")}</uui-table-head-cell>
            </uui-table-head>
            ${session.columnMappings.map(
              (m) => html`
                <uui-table-row>
                  <uui-table-cell><strong>${m.sourceHeader}</strong></uui-table-cell>
                  <uui-table-cell>
                    <div class="sample-pills">
                      ${m.sampleValues.length === 0
                        ? html`<span class="muted">${localizeTerm(this, "merchelloImportExport_emptyValue", "(empty)")}</span>`
                        : m.sampleValues.map((sv) => html`<span class="sample-pill">${sv}</span>`)}
                    </div>
                  </uui-table-cell>
                  <uui-table-cell>
                    ${m.targetField
                      ? html`<span class="status-badge ${m.confidence === "exact" ? "status-positive" : "status-info"}">
                          ${this._getConfidenceLabel(m.confidence)}
                        </span>`
                      : html`<span class="status-badge status-default">
                          ${localizeTerm(this, "merchelloImportExport_confidenceIgnored", "ignored")}
                        </span>`}
                  </uui-table-cell>
                  <uui-table-cell>
                    <select
                      class="native-select"
                      aria-label=${localizeTerm(this, "merchelloImportExport_targetFieldForAria", "Target field for %0%", m.sourceHeader)}
                      .value=${m.targetField ?? ""}
                      ?disabled=${this._isUpdatingSession || !canImportSession}
                      @change=${(e: Event) =>
                        this._handleMappingChange(m.sourceHeader, (e.target as HTMLSelectElement).value)}>
                      <option value="">${localizeTerm(this, "merchelloImportExport_ignoreColumnOption", "-- Ignore column --")}</option>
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
          <uui-button
            label=${localizeTerm(this, "merchelloImportExport_backToUploadAria", "Back to Upload")}
            look="secondary"
            @click=${() => this._goToStep(1)}>
            &larr; ${localizeTerm(this, "merchelloCommon_back", "Back")}
          </uui-button>
          <uui-button
            label=${localizeTerm(this, "merchelloImportExport_continueToOptionsAria", "Continue to Options & Inline Repair")}
            look="primary"
            color="positive"
            ?disabled=${stats.missingRequiredLabels.length > 0 || this._isUpdatingSession}
            @click=${() => this._goToStep(3)}>
            ${localizeTerm(this, "merchelloImportExport_continueToOptionsButton", "Continue to Options & Repair")} &rarr;
          </uui-button>
        </div>
      </uui-box>
    `;
  }

  private _renderStep3ReviewAndRepair() {
    if (!this._session) return nothing;
    const session = this._session;
    const canImportSession = this._canImport(session.entityType);
    const validation = session.validation;

    const filterLabels: Record<"all" | "errors" | "warnings" | "valid", string> = {
      all: localizeTerm(this, "merchelloCommon_all", "All"),
      errors: localizeTerm(this, "merchelloImportExport_severityErrors", "Errors"),
      warnings: localizeTerm(this, "merchelloImportExport_severityWarnings", "Warnings"),
      valid: localizeTerm(this, "merchelloImportExport_filterValid", "Valid"),
    };

    return html`
      ${this._renderEntityOptionsBox(session)}

      <uui-box headline=${localizeTerm(this, "merchelloImportExport_issueTriageHeadline", "Pre-Flight Issue Triage")}>
        ${validation
          ? html`
              <div class="summary-pills">
                <span class="chip ${validation.errorCount > 0 ? "chip-danger" : "chip-ok"}">
                  ${localizeTerm(this, "merchelloImportExport_chipBlockingErrorsPrefix", "Blocking Errors:")}
                  <strong>${formatNumber(validation.errorCount, 0)}</strong>
                </span>
                <span class="chip">
                  ${localizeTerm(this, "merchelloImportExport_chipWarningsPrefix", "Warnings:")}
                  <strong>${formatNumber(validation.warningCount, 0)}</strong>
                </span>
                <span class="chip">
                  ${localizeTerm(this, "merchelloImportExport_chipInfoPrefix", "Info:")}
                  <strong>${formatNumber(validation.infoCount, 0)}</strong>
                </span>
                <span class="chip">
                  ${localizeTerm(this, "merchelloImportExport_chipValidRowsPrefix", "Valid Rows:")}
                  <strong>${formatNumber(validation.validRowCount, 0)}</strong> / ${formatNumber(validation.totalRows, 0)}
                </span>
              </div>

              ${validation.groups.length === 0
                ? html`<p class="ok-banner">
                    ${localizeTerm(this, "merchelloImportExport_allRowsPassedBanner", "All rows passed validation with zero errors or warnings!")}
                  </p>`
                : html`
                    <div class="issue-groups">
                      ${validation.groups.map(
                        (g) => html`
                          <div class="issue-group-row">
                            <div class="issue-group-info">
                              <span class="status-badge status-${g.severityCssClass}">
                                ${localizeStatusLabel(this, g.severityLabel, g.severityCssClass)} (${formatNumber(g.count, 0)})
                              </span>
                              <strong>${g.sampleMessage}</strong>
                              ${g.sampleRowNumbers.length > 0
                                ? html`<span class="muted">
                                    ${localizeTerm(
                                      this,
                                      "merchelloImportExport_rowsListPrefix",
                                      "Rows: %0%",
                                      `${g.sampleRowNumbers.join(", ")}${g.count > g.sampleRowNumbers.length ? "…" : ""}`,
                                    )}
                                  </span>`
                                : nothing}
                            </div>
                            ${g.autoFixCode
                              ? html`
                                  <uui-button
                                    label=${g.autoFixLabel || localizeTerm(this, "merchelloImportExport_applyAutoFixAria", "Apply auto-fix")}
                                    look="primary"
                                    compact
                                    ?disabled=${this._isUpdatingSession || !canImportSession}
                                    @click=${() => this._applyAutoFix(g.autoFixCode!)}>
                                    ${g.autoFixLabel || localizeTerm(this, "merchelloImportExport_autoFixButton", "Auto-fix")}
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

      <uui-box headline=${localizeTerm(this, "merchelloImportExport_inlineInspectorHeadline", "Inline Spreadsheet Inspector & Cell Repair")}>
        <div class="grid-toolbar">
          <div class="filter-pills">
            ${(["all", "errors", "warnings", "valid"] as const).map(
              (f) => html`
                <uui-button
                  label=${localizeTerm(this, "merchelloImportExport_filterGridByAria", "Filter grid by %0%", filterLabels[f])}
                  look=${this._gridFilter === f ? "primary" : "secondary"}
                  compact
                  @click=${() => {
                    this._gridFilter = f;
                    this._gridPageNum = 1;
                    this._loadGrid();
                  }}>
                  ${filterLabels[f]}
                </uui-button>
              `
            )}
          </div>

          <div class="grid-search-actions">
            <uui-input
              label=${localizeTerm(this, "merchelloImportExport_searchRowsAria", "Search rows")}
              placeholder=${localizeTerm(this, "merchelloImportExport_searchRowsPlaceholder", "Search SKU, email, handle...")}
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
            <uui-button
              label=${localizeTerm(this, "merchelloImportExport_searchGridAria", "Search grid")}
              look="secondary"
              compact
              @click=${() => {
                this._gridPageNum = 1;
                this._loadGrid();
              }}>
              ${localizeTerm(this, "merchelloCommon_search", "Search")}
            </uui-button>
            ${this._pendingCellEdits.size > 0
              ? html`
                  <uui-button
                    label=${localizeTerm(this, "merchelloImportExport_saveCellEditsAria", "Save cell edits and re-validate")}
                    look="primary"
                    color="positive"
                    ?disabled=${this._isUpdatingSession || !canImportSession}
                    @click=${this._savePendingCellEdits}>
                    ${this._pendingCellEdits.size === 1
                      ? localizeTerm(this, "merchelloImportExport_saveEditsSingular", "Save %0% Edit & Re-Validate", this._pendingCellEdits.size)
                      : localizeTerm(this, "merchelloImportExport_saveEditsPlural", "Save %0% Edits & Re-Validate", this._pendingCellEdits.size)}
                  </uui-button>
                `
              : nothing}
          </div>
        </div>

        ${this._isLoadingGrid
          ? html`<div class="state-box">
              <uui-loader></uui-loader>
              <span>${localizeTerm(this, "merchelloImportExport_loadingRows", "Loading spreadsheet rows...")}</span>
            </div>`
          : !this._gridPage || this._gridPage.items.length === 0
            ? html`<p class="muted">
                ${localizeTerm(this, "merchelloImportExport_noRowsMatchFilter", "No rows match the current filter.")}
              </p>`
            : html`
                <div class="table-container grid-scroll">
                  <uui-table class="merchello-table grid-table">
                    <uui-table-head>
                      <uui-table-head-cell class="sticky-col">${localizeTerm(this, "merchelloImportExport_columnRow", "Row")}</uui-table-head-cell>
                      ${this._gridPage.columns.map((col) => html`<uui-table-head-cell>${col}</uui-table-head-cell>`)}
                    </uui-table-head>
                    ${this._gridPage.items.map(
                      (row) => html`
                        <uui-table-row class="row-${row.status}">
                          <uui-table-cell class="row-num-cell sticky-col">${row.rowNumber}</uui-table-cell>
                          ${this._gridPage!.columns.map((col) => {
                            const editKey = `${row.rowNumber}::${col}`;
                            const pending = this._pendingCellEdits.get(editKey);
                            const cellValue = pending ? (pending.value ?? "") : (row.values[col] ?? "");
                            const cellIssues = row.cellIssues[col] ?? [];
                            const hasErr = cellIssues.some((i) => i.severityCssClass === "danger");
                            const hasWarn = cellIssues.some((i) => i.severityCssClass === "warning");
                            const tooltip = cellIssues.map((i) => i.message).join(" | ");
                            return html`
                              <uui-table-cell class="grid-cell ${hasErr ? "cell-err" : hasWarn ? "cell-warn" : ""}" title=${tooltip}>
                                <input
                                  class="cell-input"
                                  aria-label=${localizeTerm(this, "merchelloImportExport_rowCellAria", "Row %0% %1%", row.rowNumber, col)}
                                  .value=${cellValue}
                                  ?disabled=${!canImportSession}
                                  @input=${(e: Event) =>
                                    this._handleCellInput(row.rowNumber, col, (e.target as HTMLInputElement).value)} />
                              </uui-table-cell>
                            `;
                          })}
                        </uui-table-row>
                      `
                    )}
                  </uui-table>
                </div>

                ${this._gridPage.totalPages > 1
                  ? html`
                      <div class="pager">
                        <uui-button
                          label=${localizeTerm(this, "merchelloImportExport_previousGridPageAria", "Previous grid page")}
                          look="secondary"
                          compact
                          ?disabled=${!this._gridPage.hasPreviousPage}
                          @click=${() => {
                            this._gridPageNum--;
                            this._loadGrid();
                          }}>
                          ${localizeTerm(this, "merchelloCommon_previous", "Previous")}
                        </uui-button>
                        <span>
                          ${localizeTerm(
                            this,
                            "merchelloImportExport_pageOfRows",
                            "Page %0% of %1% (%2% rows)",
                            this._gridPage.page,
                            this._gridPage.totalPages,
                            formatNumber(this._gridPage.totalItems, 0),
                          )}
                        </span>
                        <uui-button
                          label=${localizeTerm(this, "merchelloImportExport_nextGridPageAria", "Next grid page")}
                          look="secondary"
                          compact
                          ?disabled=${!this._gridPage.hasNextPage}
                          @click=${() => {
                            this._gridPageNum++;
                            this._loadGrid();
                          }}>
                          ${localizeTerm(this, "merchelloCommon_next", "Next")}
                        </uui-button>
                      </div>
                    `
                  : nothing}
              `}

        <div class="step-footer">
          <uui-button
            label=${localizeTerm(this, "merchelloImportExport_backToMappingAria", "Back to Column Mapping")}
            look="secondary"
            @click=${() => this._goToStep(2)}>
            &larr; ${localizeTerm(this, "merchelloImportExport_backToMappingButton", "Back to Mapping")}
          </uui-button>
          <div class="step-footer-right">
            ${this._pendingCellEdits.size > 0
              ? html`<span class="pending-edits-note">
                  ${this._pendingCellEdits.size === 1
                    ? localizeTerm(
                        this,
                        "merchelloImportExport_pendingEditsNoteSingular",
                        "Save %0% pending cell edit before previewing diff",
                        this._pendingCellEdits.size,
                      )
                    : localizeTerm(
                        this,
                        "merchelloImportExport_pendingEditsNotePlural",
                        "Save %0% pending cell edits before previewing diff",
                        this._pendingCellEdits.size,
                      )}
                </span>`
              : nothing}
            <uui-button
              label=${localizeTerm(this, "merchelloImportExport_continueToDryRunAria", "Continue to Dry-Run Diff Preview")}
              look="primary"
              color="positive"
              ?disabled=${this._isUpdatingSession || this._pendingCellEdits.size > 0}
              @click=${() => this._goToStep(4)}>
              ${localizeTerm(this, "merchelloImportExport_previewDryRunButton", "Preview Dry-Run Diff")} &rarr;
            </uui-button>
          </div>
        </div>
      </uui-box>
    `;
  }

  /** Says what a blank cell does in the chosen update mode. Orders never clear values, and "create only" never updates. */
  private _renderBlankCellHint(session: DataSyncSessionDto): unknown {
    const updateMode = session.options.updateMode;
    if (session.entityType === DataSyncEntityType.Orders || updateMode === DataSyncUpdateMode.CreateOnly) {
      return nothing;
    }

    return html`
      <span class="muted">
        ${updateMode === DataSyncUpdateMode.PatchNonEmpty
          ? localizeTerm(
              this,
              "merchelloImportExport_updateModePatchHint",
              "Blank cells and columns that are not in the file change nothing.",
            )
          : localizeTerm(
              this,
              "merchelloImportExport_updateModeFullHint",
              "A blank cell clears the value, but only after you confirm it in step 4. Names, prices, SKUs and stock are never cleared, and a column that is not in the file changes nothing.",
            )}
        ${updateMode !== DataSyncUpdateMode.PatchNonEmpty &&
        (session.entityType === DataSyncEntityType.Products || session.entityType === DataSyncEntityType.Shipping)
          ? localizeTerm(
              this,
              "merchelloImportExport_updateModeFullRemovalHint",
              "Variants, pictures and rates that are missing from the file are removed, also only after you confirm it.",
            )
          : nothing}
      </span>
    `;
  }

  private _isClearConfirmed(session: DataSyncSessionDto): boolean {
    return session.dryRunPreview !== null && this._confirmedPreview === session.dryRunPreview;
  }

  /** For example "3 variants". */
  private _describeRemoval({ kind, count }: DataSyncRecordsToRemoveDto): string {
    const number = formatNumber(count, 0);
    const isSingular = count === 1;
    switch (kind) {
      case DataSyncRemovalKind.Variant:
        return isSingular
          ? localizeTerm(this, "merchelloImportExport_lossVariantsSingular", "%0% variant", number)
          : localizeTerm(this, "merchelloImportExport_lossVariants", "%0% variants", number);
      case DataSyncRemovalKind.Picture:
        return isSingular
          ? localizeTerm(this, "merchelloImportExport_lossPicturesSingular", "%0% picture", number)
          : localizeTerm(this, "merchelloImportExport_lossPictures", "%0% pictures", number);
      case DataSyncRemovalKind.Rate:
        return isSingular
          ? localizeTerm(this, "merchelloImportExport_lossRatesSingular", "%0% rate", number)
          : localizeTerm(this, "merchelloImportExport_lossRates", "%0% rates", number);
      case DataSyncRemovalKind.ExcludedRegion:
        return isSingular
          ? localizeTerm(this, "merchelloImportExport_lossExcludedRegionsSingular", "%0% excluded region", number)
          : localizeTerm(this, "merchelloImportExport_lossExcludedRegions", "%0% excluded regions", number);
    }
  }

  /** For example "Clear 12 values and remove 3 variants". */
  private _describeLosses(values: DataSyncValuesToClearDto[], removals: DataSyncRecordsToRemoveDto[]): string {
    const count = values.reduce((total, value) => total + value.count, 0);
    const cleared = count === 1
      ? localizeTerm(this, "merchelloImportExport_lossValuesSingular", "%0% value", formatNumber(count, 0))
      : localizeTerm(this, "merchelloImportExport_lossValues", "%0% values", formatNumber(count, 0));
    const removed = removals.map((removal) => this._describeRemoval(removal)).join(", ");
    if (removals.length === 0) return localizeTerm(this, "merchelloImportExport_lossConfirmClear", "Clear %0%", cleared);
    if (values.length === 0) return localizeTerm(this, "merchelloImportExport_lossConfirmRemove", "Remove %0%", removed);
    return localizeTerm(this, "merchelloImportExport_lossConfirmBoth", "Clear %0% and remove %1%", cleared, removed);
  }

  /** Asks before the import clears values or removes records. Without the tick it leaves all of them as they are. */
  private _renderClearConfirmation(session: DataSyncSessionDto, preview: DataSyncDryRunPreviewDto): unknown {
    const values = preview.valuesToClear ?? [];
    const removals = preview.recordsToRemove ?? [];
    if (values.length === 0 && removals.length === 0) return nothing;
    const label = this._describeLosses(values, removals);

    return html`
      <div class="warn-banner" role="group" aria-labelledby="clear-values-heading" aria-describedby="clear-values-hint">
        <strong id="clear-values-heading">
          ${localizeTerm(this, "merchelloImportExport_clearValuesHeading", "This import can clear or remove existing data")}
        </strong>
        <ul>
          ${values.map((value) => html`<li>${value.column}: ${formatNumber(value.count, 0)}</li>`)}
          ${removals.map((removal) => html`<li>${this._describeRemoval(removal)}</li>`)}
        </ul>
        <p id="clear-values-hint">
          ${localizeTerm(
            this,
            "merchelloImportExport_clearValuesHint",
            "If you do not tick this, the import leaves all of this as it is. Revert cannot restore what was cleared or removed.",
          )}
        </p>
        <uui-checkbox
          label=${label}
          .checked=${this._isClearConfirmed(session)}
          ?disabled=${this._isCommitting}
          @change=${(event: Event) => {
            this._confirmedPreview = (event.target as HTMLInputElement).checked ? session.dryRunPreview : null;
          }}>
          ${label}
        </uui-checkbox>
      </div>
    `;
  }

  /** What the import will replace or leave out, so it can be read before the import is started. */
  private _renderPreviewWarnings(warnings: string[]): unknown {
    if (warnings.length === 0) return nothing;

    return html`
      <div class="warn-banner" role="status">
        <strong>${localizeTerm(this, "merchelloImportExport_previewWarningsHeading", "Check before you import")}</strong>
        <ul>
          ${warnings.map((warning) => html`<li>${warning}</li>`)}
        </ul>
      </div>
    `;
  }

  private _renderEntityOptionsBox(session: DataSyncSessionDto) {
    const opts = session.options;
    const preview = session.dryRunPreview;

    return html`
      <uui-box headline=${localizeTerm(this, "merchelloImportExport_importOptionsHeadline", "Import Options (%0%)", getEntityLabel(session.entityType))}>
        <div class="options-grid">
          <div class="control-group">
            <uui-label for="opt-update-mode">
              ${localizeTerm(this, "merchelloImportExport_updateModeLabel", "Duplicate Handling / Update Mode")}
            </uui-label>
            <select
              id="opt-update-mode"
              class="native-select"
              aria-label=${localizeTerm(this, "merchelloImportExport_updateModeAria", "Update mode")}
              .value=${String(opts.updateMode)}
              @change=${(e: Event) =>
                this._updateOption("updateMode", Number((e.target as HTMLSelectElement).value) as DataSyncUpdateMode)}>
              <option value=${DataSyncUpdateMode.CreateAndUpdate} ?selected=${opts.updateMode === DataSyncUpdateMode.CreateAndUpdate}>
                ${localizeTerm(this, "merchelloImportExport_updateModeCreateAndUpdate", "Create new & update existing")}
              </option>
              <option value=${DataSyncUpdateMode.CreateOnly} ?selected=${opts.updateMode === DataSyncUpdateMode.CreateOnly}>
                ${localizeTerm(this, "merchelloImportExport_updateModeCreateOnly", "Create new only (skip existing)")}
              </option>
              <option value=${DataSyncUpdateMode.PatchNonEmpty} ?selected=${opts.updateMode === DataSyncUpdateMode.PatchNonEmpty}>
                ${localizeTerm(this, "merchelloImportExport_updateModePatchNonEmpty", "Patch non-empty fields only")}
              </option>
            </select>
            ${this._renderBlankCellHint(session)}
            ${session.entityType === DataSyncEntityType.Orders
              ? html`
                  <span class="muted">
                    ${localizeTerm(
                      this,
                      "merchelloImportExport_ordersUpdateModeHint",
                      "On re-import, updates sync forward status, shipments, tracking, payments, refunds & cancellations for imported orders only.",
                    )}
                  </span>
                `
              : nothing}
            ${session.entityType === DataSyncEntityType.Shipping
              ? html`
                  <span class="muted">
                    ${localizeTerm(
                      this,
                      "merchelloImportExport_shippingUpdateModeHint",
                      "Matches existing shipping options by Warehouse + Name. Update replaces rates/tiers while preserving postcode rules and delivery-date schedules.",
                    )}
                  </span>
                `
              : nothing}
            ${session.entityType === DataSyncEntityType.Reviews
              ? html`
                  <span class="muted">
                    ${localizeTerm(
                      this,
                      "merchelloImportExport_reviewsUpdateModeHint",
                      "Deduplicates by external review ID or product + author email + review date. Verified-buyer badges are cross-checked against imported orders.",
                    )}
                  </span>
                `
              : nothing}
          </div>

          ${session.entityType !== DataSyncEntityType.Customers && session.entityType !== DataSyncEntityType.Reviews && this._warehouses.length > 0
            ? html`
                <div class="control-group">
                  <uui-label for="opt-warehouse">
                    ${localizeTerm(this, "merchelloImportExport_defaultWarehouseLabel", "Default Warehouse")}
                  </uui-label>
                  <select
                    id="opt-warehouse"
                    class="native-select"
                    aria-label=${localizeTerm(this, "merchelloImportExport_defaultWarehouseLabel", "Default Warehouse")}
                    .value=${opts.defaultWarehouseId ?? ""}
                    @change=${(e: Event) =>
                      this._updateOption("defaultWarehouseId", (e.target as HTMLSelectElement).value || null)}>
                    <option value="">
                      ${localizeTerm(this, "merchelloImportExport_autoFirstWarehouseOption", "Auto (First configured warehouse)")}
                    </option>
                    ${this._warehouses.map((w) => html`<option value=${w.id} ?selected=${opts.defaultWarehouseId === w.id}>${w.name}</option>`)}
                  </select>
                </div>
              `
            : nothing}

          ${session.entityType === DataSyncEntityType.Products
            ? html`
                <div class="control-group">
                  <uui-label for="opt-tax-mode">
                    ${localizeTerm(this, "merchelloImportExport_productPricesCsvLabel", "Product Prices in CSV")}
                  </uui-label>
                  <select
                    id="opt-tax-mode"
                    class="native-select"
                    aria-label=${localizeTerm(this, "merchelloImportExport_productTaxPriceModeAria", "Product tax price mode")}
                    .value=${String(opts.taxPriceMode)}
                    @change=${(e: Event) =>
                      this._updateOption("taxPriceMode", Number((e.target as HTMLSelectElement).value) as DataSyncTaxPriceMode)}>
                    ${this._renderTaxModeOption(
                      DataSyncTaxPriceMode.AutoDetect,
                      opts.taxPriceMode,
                      localizeTerm(this, "merchelloImportExport_fileTaxAsIs", "Store prices as they are in the file"),
                    )}
                    ${this._renderTaxModeOption(
                      DataSyncTaxPriceMode.GrossIncludingTax,
                      opts.taxPriceMode,
                      localizeTerm(this, "merchelloImportExport_fileTaxIncluded", "Prices in the file include tax"),
                    )}
                    ${this._renderTaxModeOption(
                      DataSyncTaxPriceMode.NetExcludingTax,
                      opts.taxPriceMode,
                      localizeTerm(this, "merchelloImportExport_fileTaxExcluded", "Prices in the file exclude tax"),
                    )}
                  </select>
                  ${this._renderStoreTaxHint(session.dryRunPreview)}
                </div>

                ${opts.taxPriceMode !== DataSyncTaxPriceMode.AutoDetect
                  ? html`
                      <div class="control-group">
                        <uui-label for="opt-tax-rate">
                          ${localizeTerm(this, "merchelloImportExport_sourceTaxRateLabel", "Source Tax Rate % (e.g. 20)")}
                        </uui-label>
                        <uui-input
                          id="opt-tax-rate"
                          type="number"
                          step="0.0001"
                          label=${localizeTerm(this, "merchelloImportExport_sourceTaxRateAria", "Source tax rate percent")}
                          placeholder=${localizeTerm(this, "merchelloImportExport_useTaxGroupRatePlaceholder", "Use Tax Group rate")}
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
                        <uui-label for="opt-tax-group">
                          ${localizeTerm(this, "merchelloImportExport_defaultTaxGroupLabel", "Default Tax Group (Taxable Products)")}
                        </uui-label>
                        <select
                          id="opt-tax-group"
                          class="native-select"
                          aria-label=${localizeTerm(this, "merchelloImportExport_defaultTaxGroupAria", "Default tax group")}
                          .value=${opts.defaultTaxGroupId ?? ""}
                          @change=${(e: Event) =>
                            this._updateOption("defaultTaxGroupId", (e.target as HTMLSelectElement).value || null)}>
                          <option value="">
                            ${localizeTerm(this, "merchelloImportExport_autoDefaultTaxGroupOption", "Auto (Store default tax group)")}
                          </option>
                          ${this._taxGroups.map(
                            (tg) => html`<option value=${tg.id} ?selected=${opts.defaultTaxGroupId === tg.id}>${tg.name} (${formatTaxRate(tg.taxPercentage, 1)}%)</option>`
                          )}
                        </select>
                      </div>
                    `
                  : nothing}

                <div class="control-group">
                  <uui-label for="opt-url-mode">
                    ${localizeTerm(this, "merchelloImportExport_urlPreservationLabel", "Product URL Preservation Strategy")}
                  </uui-label>
                  <select
                    id="opt-url-mode"
                    class="native-select"
                    aria-label=${localizeTerm(this, "merchelloImportExport_urlPreservationLabel", "Product URL Preservation Strategy")}
                    .value=${String(opts.urlMode)}
                    @change=${(e: Event) =>
                      this._updateOption("urlMode", Number((e.target as HTMLSelectElement).value) as DataSyncUrlMode)}>
                    <option value=${DataSyncUrlMode.PreserveSourcePrefix} ?selected=${opts.urlMode === DataSyncUrlMode.PreserveSourcePrefix}>
                      ${localizeTerm(this, "merchelloImportExport_urlModePreservePrefix", "Preserve /products/{handle} URLs (Recommended for SEO)")}
                    </option>
                    <option value=${DataSyncUrlMode.RootHandleWithRedirects} ?selected=${opts.urlMode === DataSyncUrlMode.RootHandleWithRedirects}>
                      ${localizeTerm(this, "merchelloImportExport_urlModeRootRedirects", "Use /{handle} + Generate 301 Redirect Map CSV")}
                    </option>
                  </select>
                </div>

                ${opts.urlMode === DataSyncUrlMode.PreserveSourcePrefix
                  ? html`
                      <div class="control-group">
                        <uui-label for="opt-url-prefix">
                          ${localizeTerm(this, "merchelloImportExport_urlPrefixLabel", "URL Prefix")}
                        </uui-label>
                        <uui-input
                          id="opt-url-prefix"
                          label=${localizeTerm(this, "merchelloImportExport_urlPrefixAria", "Product URL prefix")}
                          .value=${opts.urlPrefix || "products"}
                          @change=${(e: Event) =>
                            this._updateOption("urlPrefix", (e.target as HTMLInputElement).value.trim() || "products")}>
                        </uui-input>
                      </div>
                    `
                  : nothing}

                <div class="toggle-group">
                  <uui-toggle
                    label=${localizeTerm(
                      this,
                      "merchelloImportExport_localiseBodyImagesAria",
                      "Download and re-host embedded Shopify CDN images in HTML descriptions",
                    )}
                    .checked=${opts.localizeBodyHtmlImages}
                    @change=${(e: Event) =>
                      this._updateOption("localizeBodyHtmlImages", (e.target as HTMLInputElement).checked)}>
                    ${localizeTerm(this, "merchelloImportExport_localiseBodyImagesLabel", "Localise Body (HTML) Shopify CDN Images")}
                  </uui-toggle>
                  <uui-toggle
                    label=${localizeTerm(
                      this,
                      "merchelloImportExport_normaliseOptionValuesAria",
                      "Normalise slugified option values like a-1 and white without changing URLs",
                    )}
                    .checked=${opts.normalizeOptionValues}
                    @change=${(e: Event) =>
                      this._updateOption("normalizeOptionValues", (e.target as HTMLInputElement).checked)}>
                    ${localizeTerm(this, "merchelloImportExport_normaliseOptionValuesLabel", "Normalise Option Labels (e.g. a-1 -> A1, white -> White)")}
                  </uui-toggle>
                  <uui-toggle
                    label=${localizeTerm(
                      this,
                      "merchelloImportExport_continueOnImageFailureAria",
                      "Continue importing products even if an external image fails to download",
                    )}
                    .checked=${opts.continueOnImageFailure}
                    @change=${(e: Event) =>
                      this._updateOption("continueOnImageFailure", (e.target as HTMLInputElement).checked)}>
                    ${localizeTerm(this, "merchelloImportExport_continueOnImageFailureLabel", "Continue on image download failure")}
                  </uui-toggle>
                </div>
              `
            : nothing}

          ${session.entityType === DataSyncEntityType.Inventory
            ? html`
                <div class="control-group">
                  <uui-label for="opt-stock-src">
                    ${localizeTerm(this, "merchelloImportExport_stockQuantitySourceLabel", "Stock Quantity Source")}
                  </uui-label>
                  <select
                    id="opt-stock-src"
                    class="native-select"
                    aria-label=${localizeTerm(this, "merchelloImportExport_stockQuantitySourceLabel", "Stock Quantity Source")}
                    .value=${String(opts.inventoryStockSource)}
                    @change=${(e: Event) =>
                      this._updateOption("inventoryStockSource", Number((e.target as HTMLSelectElement).value) as DataSyncInventoryStockSource)}>
                    <option value=${DataSyncInventoryStockSource.Available} ?selected=${opts.inventoryStockSource === DataSyncInventoryStockSource.Available}>
                      ${localizeTerm(this, "merchelloImportExport_stockSourceAvailable", "Available (excludes open committed orders — Recommended)")}
                    </option>
                    <option value=${DataSyncInventoryStockSource.OnHand} ?selected=${opts.inventoryStockSource === DataSyncInventoryStockSource.OnHand}>
                      ${localizeTerm(this, "merchelloImportExport_stockSourceOnHand", "On Hand (physical total stock)")}
                    </option>
                  </select>
                </div>
              `
            : nothing}

          ${session.entityType === DataSyncEntityType.Customers
            ? html`
                <div class="control-group">
                  <uui-label for="opt-missing-email">
                    ${localizeTerm(this, "merchelloImportExport_blankEmailPolicyLabel", "Blank Email Policy")}
                  </uui-label>
                  <select
                    id="opt-missing-email"
                    class="native-select"
                    aria-label=${localizeTerm(this, "merchelloImportExport_blankEmailPolicyLabel", "Blank Email Policy")}
                    .value=${String(opts.missingEmailPolicy)}
                    @change=${(e: Event) =>
                      this._updateOption("missingEmailPolicy", Number((e.target as HTMLSelectElement).value) as DataSyncMissingEmailPolicy)}>
                    <option value=${DataSyncMissingEmailPolicy.SynthesizePlaceholder} ?selected=${opts.missingEmailPolicy === DataSyncMissingEmailPolicy.SynthesizePlaceholder}>
                      ${localizeTerm(this, "merchelloImportExport_emailPolicySynthesise", "Synthesise deterministic placeholder email (preserves orders)")}
                    </option>
                    <option value=${DataSyncMissingEmailPolicy.Skip} ?selected=${opts.missingEmailPolicy === DataSyncMissingEmailPolicy.Skip}>
                      ${localizeTerm(this, "merchelloImportExport_emailPolicySkip", "Skip rows without email")}
                    </option>
                    <option value=${DataSyncMissingEmailPolicy.FlagForReview} ?selected=${opts.missingEmailPolicy === DataSyncMissingEmailPolicy.FlagForReview}>
                      ${localizeTerm(this, "merchelloImportExport_emailPolicyBlock", "Block import until edited inline")}
                    </option>
                  </select>
                </div>
              `
            : nothing}

          ${session.entityType === DataSyncEntityType.Orders
            ? html`
                <div class="control-group">
                  <uui-label for="opt-order-tax-mode">
                    ${localizeTerm(this, "merchelloImportExport_orderTaxModeLabel", "Order prices in the file")}
                  </uui-label>
                  <select
                    id="opt-order-tax-mode"
                    class="native-select"
                    aria-label=${localizeTerm(this, "merchelloImportExport_orderTaxModeLabel", "Order prices in the file")}
                    .value=${String(opts.orderTaxMode)}
                    @change=${(e: Event) =>
                      this._updateOption("orderTaxMode", Number((e.target as HTMLSelectElement).value) as DataSyncTaxPriceMode)}>
                    ${this._renderTaxModeOption(
                      DataSyncTaxPriceMode.AutoDetect,
                      opts.orderTaxMode,
                      localizeTerm(this, "merchelloImportExport_orderTaxModeAuto", "Work it out for each order (recommended)"),
                    )}
                    ${this._renderTaxModeOption(
                      DataSyncTaxPriceMode.GrossIncludingTax,
                      opts.orderTaxMode,
                      localizeTerm(this, "merchelloImportExport_fileTaxIncluded", "Prices in the file include tax"),
                    )}
                    ${this._renderTaxModeOption(
                      DataSyncTaxPriceMode.NetExcludingTax,
                      opts.orderTaxMode,
                      localizeTerm(this, "merchelloImportExport_fileTaxExcluded", "Prices in the file exclude tax"),
                    )}
                  </select>
                </div>
                <div class="control-group">
                  <uui-label for="opt-fx-mode">
                    ${localizeTerm(this, "merchelloImportExport_paymentFxPolicyLabel", "Payment & FX Rounding Policy")}
                  </uui-label>
                  <select
                    id="opt-fx-mode"
                    class="native-select"
                    aria-label=${localizeTerm(this, "merchelloImportExport_paymentReconciliationAria", "Payment reconciliation mode")}
                    .value=${String(opts.paymentReconciliationMode)}
                    @change=${(e: Event) =>
                      this._updateOption("paymentReconciliationMode", Number((e.target as HTMLSelectElement).value) as DataSyncPaymentReconciliationMode)}>
                    <option value=${DataSyncPaymentReconciliationMode.TrustSourceFinancialStatus} ?selected=${opts.paymentReconciliationMode === DataSyncPaymentReconciliationMode.TrustSourceFinancialStatus}>
                      ${localizeTerm(
                        this,
                        "merchelloImportExport_paymentModeTrustSource",
                        "Trust Shopify Financial Status (Recommended for FX drift)",
                      )}
                    </option>
                    <option value=${DataSyncPaymentReconciliationMode.StrictLedgerBalance} ?selected=${opts.paymentReconciliationMode === DataSyncPaymentReconciliationMode.StrictLedgerBalance}>
                      ${localizeTerm(
                        this,
                        "merchelloImportExport_paymentModeStrict",
                        "Strict Source Amounts (exact Outstanding/Refund columns)",
                      )}
                    </option>
                  </select>
                </div>
                <div class="control-group">
                  <uui-label for="opt-inv-prefix">
                    ${localizeTerm(this, "merchelloImportExport_invoicePrefixOverrideLabel", "Invoice Number Prefix Override (Optional)")}
                  </uui-label>
                  <uui-input
                    id="opt-inv-prefix"
                    label=${localizeTerm(this, "merchelloImportExport_invoicePrefixOverrideAria", "Invoice number prefix override")}
                    placeholder=${localizeTerm(
                      this,
                      "merchelloImportExport_invoicePrefixPlaceholder",
                      "Leave blank to preserve exact source numbers (e.g. ORD-1001)",
                    )}
                    .value=${opts.invoiceNumberPrefixOverride ?? ""}
                    @change=${(e: Event) =>
                      this._updateOption("invoiceNumberPrefixOverride", (e.target as HTMLInputElement).value.trim() || null)}>
                  </uui-input>
                </div>
                <div class="toggle-group">
                  <uui-toggle
                    label=${localizeTerm(
                      this,
                      "merchelloImportExport_backfillCogsAria",
                      "Backfill line item cost of goods from matched catalogue products",
                    )}
                    .checked=${opts.backfillLineItemCostFromProduct}
                    @change=${(e: Event) =>
                      this._updateOption("backfillLineItemCostFromProduct", (e.target as HTMLInputElement).checked)}>
                    ${localizeTerm(this, "merchelloImportExport_backfillCogsLabel", "Backfill COGS from linked catalogue products")}
                  </uui-toggle>
                </div>
              `
            : nothing}

          ${session.entityType === DataSyncEntityType.Shipping
            ? html`
                <div class="toggle-group">
                  <uui-toggle
                    label=${localizeTerm(
                      this,
                      "merchelloImportExport_syncWarehouseRegionsAria",
                      "Add imported shipping countries and regions to warehouse service regions",
                    )}
                    .checked=${opts.syncWarehouseServiceRegions}
                    @change=${(e: Event) =>
                      this._updateOption("syncWarehouseServiceRegions", (e.target as HTMLInputElement).checked)}>
                    ${localizeTerm(
                      this,
                      "merchelloImportExport_syncWarehouseRegionsLabel",
                      "Sync warehouse service regions from imported destinations",
                    )}
                  </uui-toggle>
                  <uui-toggle
                    label=${localizeTerm(
                      this,
                      "merchelloImportExport_createMissingWarehousesAria",
                      "Automatically create warehouses for unmatched source fulfilment locations",
                    )}
                    .checked=${opts.createMissingWarehouses}
                    @change=${(e: Event) =>
                      this._updateOption("createMissingWarehouses", (e.target as HTMLInputElement).checked)}>
                    ${localizeTerm(
                      this,
                      "merchelloImportExport_createMissingWarehousesLabel",
                      "Auto-create missing warehouses from source locations",
                    )}
                  </uui-toggle>
                </div>
              `
            : nothing}

          ${session.entityType === DataSyncEntityType.Reviews
            ? html`
                <div class="toggle-group">
                  <uui-toggle
                    label=${localizeTerm(
                      this,
                      "merchelloImportExport_localizeReviewPhotosAria",
                      "Download external review photo URLs into local media storage",
                    )}
                    .checked=${opts.localizeReviewPhotos ?? true}
                    @change=${(e: Event) =>
                      this._updateOption("localizeReviewPhotos", (e.target as HTMLInputElement).checked)}>
                    ${localizeTerm(
                      this,
                      "merchelloImportExport_localizeReviewPhotosLabel",
                      "Download & locally host external review photos (Judge.me / CDN)",
                    )}
                  </uui-toggle>
                  <uui-toggle
                    label=${localizeTerm(
                      this,
                      "merchelloImportExport_continueOnImageFailureAria",
                      "Continue importing rows if an external photo download fails",
                    )}
                    .checked=${opts.continueOnImageFailure}
                    @change=${(e: Event) =>
                      this._updateOption("continueOnImageFailure", (e.target as HTMLInputElement).checked)}>
                    ${localizeTerm(
                      this,
                      "merchelloImportExport_continueOnImageFailureLabel",
                      "Continue if an external photo fails to download",
                    )}
                  </uui-toggle>
                </div>
              `
            : nothing}
        </div>

        ${preview && preview.detectedLocations.length > 0 && this._warehouses.length > 0
          ? html`
              <div class="location-map">
                <strong>
                  ${localizeTerm(this, "merchelloImportExport_detectedLocationsHeading", "Detected Source Locations -> Merchello Warehouses")}
                </strong>
                ${preview.detectedLocations.map(
                  (loc) => html`
                    <div class="location-row">
                      <span>${loc}</span>
                      <select
                        class="native-select"
                        aria-label=${localizeTerm(this, "merchelloImportExport_mapLocationAria", "Map location %0% to warehouse", loc)}
                        .value=${opts.locationWarehouseMap[loc] ?? ""}
                        @change=${(e: Event) =>
                          this._updateLocationWarehouse(loc, (e.target as HTMLSelectElement).value)}>
                        <option value="">${localizeTerm(this, "merchelloImportExport_useDefaultWarehouseOption", "Use Default Warehouse")}</option>
                        ${this._warehouses.map((w) => html`<option value=${w.id} ?selected=${opts.locationWarehouseMap[loc] === w.id}>${w.name}</option>`)}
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

  private _renderTaxModeOption(value: DataSyncTaxPriceMode, chosen: DataSyncTaxPriceMode, label: string) {
    return html`<option value=${value} ?selected=${chosen === value}>${label}</option>`;
  }

  /** Says what the store's own prices are, because the prices in the file are converted to that. */
  private _renderStoreTaxHint(preview: DataSyncDryRunPreviewDto | null) {
    if (preview?.storePricesIncludeTax === undefined || preview.storePricesIncludeTax === null) return nothing;
    return html`
      <span class="muted">
        ${preview.storePricesIncludeTax
          ? localizeTerm(this, "merchelloImportExport_storePricesIncludeTax", "Prices in this store include tax.")
          : localizeTerm(this, "merchelloImportExport_storePricesExcludeTax", "Prices in this store exclude tax.")}
      </span>
    `;
  }

  private _renderStep4DryRun() {
    if (!this._session) return nothing;
    const session = this._session;
    const preview = session.dryRunPreview;
    const validation = session.validation;
    const hasBlockingErrors = (validation?.errorCount ?? 0) > 0;

    return html`
      <uui-box headline=${localizeTerm(this, "merchelloImportExport_step4Headline", "Step 4: Dry-Run Diff Preview (Zero Database Changes Yet)")}>
        ${hasBlockingErrors
          ? html`
              <div class="alert-danger" role="alert">
                ${(validation?.errorCount ?? 0) === 1
                  ? localizeTerm(
                      this,
                      "merchelloImportExport_blockingErrorsBannerSingular",
                      "%0% blocking validation error must be resolved in Step 3 before starting the import.",
                      formatNumber(validation?.errorCount ?? 0, 0),
                    )
                  : localizeTerm(
                      this,
                      "merchelloImportExport_blockingErrorsBannerPlural",
                      "%0% blocking validation errors must be resolved in Step 3 before starting the import.",
                      formatNumber(validation?.errorCount ?? 0, 0),
                    )}
              </div>
            `
          : nothing}

        ${preview
          ? html`
              <div class="kpi-strip">
                <div class="kpi-card">
                  <span>${localizeTerm(this, "merchelloImportExport_kpiWillCreate", "Will Create")}</span>
                  <strong class="text-ok">${formatNumber(preview.willCreateCount, 0)}</strong>
                </div>
                <div class="kpi-card">
                  <span>${localizeTerm(this, "merchelloImportExport_kpiWillUpdate", "Will Update")}</span>
                  <strong>${formatNumber(preview.willUpdateCount, 0)}</strong>
                </div>
                <div class="kpi-card">
                  <span>${localizeTerm(this, "merchelloImportExport_kpiWillSkip", "Will Skip")}</span>
                  <strong>${formatNumber(preview.willSkipCount, 0)}</strong>
                </div>
                ${preview.variantCount > 0
                  ? html`
                      <div class="kpi-card">
                        <span>${localizeTerm(this, "merchelloImportExport_kpiVariantsMedia", "Variants / Media")}</span>
                        <strong>
                          ${preview.variantCount === 1
                            ? localizeTerm(this, "merchelloImportExport_countVariantSingular", "%0% variant", formatNumber(preview.variantCount, 0))
                            : localizeTerm(this, "merchelloImportExport_countVariantPlural", "%0% variants", formatNumber(preview.variantCount, 0))}
                        </strong>
                        <span class="muted">
                          ${localizeTerm(
                            this,
                            "merchelloImportExport_mediaCountsSummary",
                            "%0% product imgs · %1% HTML imgs",
                            formatNumber(preview.imagesToDownloadCount, 0),
                            formatNumber(preview.bodyHtmlImagesToLocalizeCount, 0),
                          )}
                        </span>
                      </div>
                    `
                  : nothing}
                ${preview.customerLinkRatePercent !== null
                  ? html`
                      <div class="kpi-card">
                        <span>${localizeTerm(this, "merchelloImportExport_kpiCustomerLinkage", "Customer Linkage")}</span>
                        <strong class="text-ok">${formatNumber(preview.customerLinkRatePercent, 1)}%</strong>
                        <span class="muted">
                          ${localizeTerm(this, "merchelloImportExport_autoCreateCount", "%0% auto-create", formatNumber(preview.autoCreateCustomerCount, 0))}
                        </span>
                      </div>
                    `
                  : nothing}
                ${preview.productLineItemLinkRatePercent !== null
                  ? html`
                      <div class="kpi-card">
                        <span>${localizeTerm(this, "merchelloImportExport_kpiProductLineLinkage", "Product Line Linkage")}</span>
                        <strong class="text-ok">${formatNumber(preview.productLineItemLinkRatePercent, 1)}%</strong>
                        <span class="muted">
                          ${localizeTerm(
                            this,
                            "merchelloImportExport_lineItemMatchSummary",
                            "%0% SKU · %1% title",
                            formatNumber(preview.skuMatchedLineItemCount, 0),
                            formatNumber(preview.legacyTitleMatchedLineItemCount, 0),
                          )}
                        </span>
                      </div>
                    `
                  : nothing}
              </div>

              ${preview.orderNumberRange
                ? html`<p class="meta-line">
                    <strong>${localizeTerm(this, "merchelloImportExport_orderRangePrefix", "Order Number Range:")}</strong>
                    ${preview.orderNumberRange} ·
                    <strong>${localizeTerm(this, "merchelloImportExport_orderTaxCountsPrefix", "Tax:")}</strong>
                    ${localizeTerm(
                      this,
                      "merchelloImportExport_orderTaxCounts",
                      "included in the prices of %0% order(s), added on top for %1%, none for %2%",
                      formatNumber(preview.taxInclusiveOrderCount, 0),
                      formatNumber(preview.taxExclusiveOrderCount, 0),
                      formatNumber(preview.untaxedOrderCount, 0),
                    )} ·
                    <strong>${localizeTerm(this, "merchelloImportExport_fxDriftOrdersPrefix", "FX Drift Orders:")}</strong>
                    ${formatNumber(preview.fxDriftOrderCount, 0)}
                  </p>`
                : nothing}

              ${this._renderPreviewWarnings(preview.warnings)}
              ${this._renderClearConfirmation(session, preview)}

              ${preview.openUnfulfilledPaidOrders.length > 0
                ? html`
                    <div class="warn-banner">
                      <strong>
                        ${localizeTerm(
                          this,
                          "merchelloImportExport_openUnfulfilledPaidOrdersHeading",
                          "Open Paid Unfulfilled Orders (%0%):",
                          preview.openUnfulfilledPaidOrders.length,
                        )}
                      </strong>
                      ${localizeTerm(
                        this,
                        "merchelloImportExport_openUnfulfilledPaidOrdersMessage",
                        "%0% — These will import as Ready to Fulfil so you can ship them after cutover.",
                        preview.openUnfulfilledPaidOrders.join(", "),
                      )}
                    </div>
                  `
                : nothing}

              ${preview.sampleUrlPreviews.length > 0
                ? html`
                    <h4>${localizeTerm(this, "merchelloImportExport_urlPreviewHeading", "Product URL Preservation Preview")}</h4>
                    <div class="table-container">
                      <uui-table class="merchello-table">
                        <uui-table-head>
                          <uui-table-head-cell>${localizeTerm(this, "merchelloImportExport_columnHandle", "Handle")}</uui-table-head-cell>
                          <uui-table-head-cell>${localizeTerm(this, "merchelloImportExport_columnSourceUrl", "Source Shopify URL")}</uui-table-head-cell>
                          <uui-table-head-cell>${localizeTerm(this, "merchelloImportExport_columnTargetUrl", "Merchello URL")}</uui-table-head-cell>
                          <uui-table-head-cell>${localizeTerm(this, "merchelloImportExport_columnSeoRedirect", "SEO Redirect")}</uui-table-head-cell>
                        </uui-table-head>
                        ${preview.sampleUrlPreviews.map(
                          (u) => html`
                            <uui-table-row>
                              <uui-table-cell>${u.handle}</uui-table-cell>
                              <uui-table-cell><code>${u.sourceUrl}</code></uui-table-cell>
                              <uui-table-cell><code>${u.targetUrl}</code></uui-table-cell>
                              <uui-table-cell>
                                ${u.sourceUrl === u.targetUrl
                                  ? html`<uui-tag color="positive" look="primary">
                                      ${localizeTerm(this, "merchelloImportExport_badgeExactMatch", "Exact Match")}
                                    </uui-tag>`
                                  : html`<span class="status-badge status-warning">
                                      ${localizeTerm(this, "merchelloImportExport_badge301Generated", "301 CSV Generated")}
                                    </span>`}
                              </uui-table-cell>
                            </uui-table-row>
                          `
                        )}
                      </uui-table>
                    </div>
                  `
                : nothing}

              ${preview.samplePricePreviews.length > 0 && session.options.taxPriceMode !== DataSyncTaxPriceMode.AutoDetect
                ? html`
                    <h4>${localizeTerm(this, "merchelloImportExport_filePricesHeading", "Prices after the import")}</h4>
                    ${this._renderStoreTaxHint(preview)}
                    <div class="table-container">
                      <uui-table class="merchello-table">
                        <uui-table-head>
                          <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_sku", "SKU")}</uui-table-head-cell>
                          <uui-table-head-cell>${localizeTerm(this, "merchelloImportExport_columnFilePrice", "Price in the file")}</uui-table-head-cell>
                          <uui-table-head-cell>${localizeTerm(this, "merchelloImportExport_columnTaxRate", "Tax Rate")}</uui-table-head-cell>
                          <uui-table-head-cell>${localizeTerm(this, "merchelloImportExport_columnStorePrice", "Price in the store")}</uui-table-head-cell>
                        </uui-table-head>
                        ${preview.samplePricePreviews.map(
                          (p) => html`
                            <uui-table-row>
                              <uui-table-cell>${p.sku}</uui-table-cell>
                              <uui-table-cell>${formatCurrency(p.sourcePrice)}</uui-table-cell>
                              <uui-table-cell>${formatTaxRate(p.taxRatePercent, 1)}%</uui-table-cell>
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
                      <strong>${localizeTerm(this, "merchelloImportExport_safetyGuaranteesHeading", "Safety Guarantees Active for This Run")}</strong>
                      <ul>
                        ${preview.historicalSafetyGuarantees.map((g) => html`<li>${g}</li>`)}
                      </ul>
                    </div>
                  `
                : nothing}
            `
          : nothing}

        <div class="step-footer">
          <uui-button
            label=${localizeTerm(this, "merchelloImportExport_backToRepairAria", "Back to Options & Repair")}
            look="secondary"
            @click=${() => this._goToStep(3)}>
            &larr; ${localizeTerm(this, "merchelloImportExport_backToRepairButton", "Back to Repair")}
          </uui-button>
          <uui-button
            label=${localizeTerm(this, "merchelloImportExport_startImportNowAria", "Start Import Now")}
            look="primary"
            color="positive"
            ?disabled=${hasBlockingErrors || this._isCommitting || !this._canImport(session.entityType)}
            @click=${this._commitImport}>
            ${this._isCommitting
              ? localizeTerm(this, "merchelloImportExport_startingImport", "Starting import...")
              : localizeTerm(this, "merchelloImportExport_commitAndImportButton", "Commit & Import %0%", getEntityLabel(session.entityType))}
          </uui-button>
        </div>
      </uui-box>
    `;
  }

  private _renderStep5LiveExecution() {
    const run = this._activeRun;
    if (!run) return nothing;

    const isRunning = run.status === DataSyncRunStatus.Queued || run.status === DataSyncRunStatus.Running;
    const nextEntity = getNextPermittedMigrationEntity(run.entityType, this.#permissions);

    return html`
      <uui-box headline=${localizeTerm(this, "merchelloImportExport_step5Headline", "Step 5: Live Import Execution & Verification")}>
        <div class="live-head">
          <div>
            <span class="status-badge status-${run.statusCssClass}">
              ${localizeStatusLabel(this, run.statusLabel, run.statusCssClass)}
            </span>
            <strong>
              ${localizeTerm(this, "merchelloImportExport_entityImportTitle", "%0% Import", getEntityLabel(run.entityType))}
            </strong>
            <p class="muted">${run.stageMessage || localizeTerm(this, "merchelloImportExport_workingMessage", "Working...")}</p>
          </div>
          <div class="live-actions">
            ${run.canCancel && this._canImport(run.entityType)
              ? html`<uui-button
                  label=${localizeTerm(this, "merchelloImportExport_cancelImportAria", "Cancel import")}
                  look="secondary"
                  color="danger"
                  @click=${this._cancelActiveRun}>
                  ${localizeTerm(this, "merchelloImportExport_cancelRunButton", "Cancel run")}
                </uui-button>`
              : nothing}
            ${run.canRevert && this._canRevert(run.entityType)
              ? this._confirmRevert
                ? html`
                    <uui-button
                      label=${localizeTerm(this, "merchelloImportExport_confirmRevertRunAria", "Confirm revert run")}
                      look="primary"
                      color="danger"
                      ?disabled=${this._isReverting}
                      @click=${this._revertActiveRun}>
                      ${this._isReverting
                        ? localizeTerm(this, "merchelloImportExport_reverting", "Reverting...")
                        : localizeTerm(this, "merchelloImportExport_confirmRevertRunButton", "Confirm revert run")}
                    </uui-button>
                    <uui-button
                      label=${localizeTerm(this, "merchelloImportExport_keepImportedDataAria", "Keep imported data")}
                      look="secondary"
                      @click=${() => {
                        this._confirmRevert = false;
                      }}>
                      ${localizeTerm(this, "merchelloCommon_cancel", "Cancel")}
                    </uui-button>
                  `
                : html`
                    <uui-button
                      label=${localizeTerm(this, "merchelloImportExport_revertRun", "Revert run")}
                      look="outline"
                      color="danger"
                      @click=${() => {
                        this._confirmRevert = true;
                      }}>
                      ${localizeTerm(this, "merchelloImportExport_revertRun", "Revert run")}
                    </uui-button>
                  `
              : nothing}
          </div>
        </div>

        ${this._confirmRevert && run.canRevert && this._canRevert(run.entityType)
          ? html`<p class="revert-hint" role="status">${localizeTerm(
                this,
                "merchelloImportExport_revertScopeHint",
                "Reverting removes what this import created and puts stock levels back. Records that the import only updated keep their imported values, because their old values were not stored. Products and customers that were used since then, for example in an order, stay.",
              )}</p>`
          : nothing}

        <div class="progress-bar-track" role="progressbar" aria-valuenow=${run.progressPercent} aria-valuemin="0" aria-valuemax="100">
          <div class="progress-bar-fill ${run.statusCssClass}" style="width: ${run.progressPercent}%"></div>
        </div>

        <div class="kpi-strip">
          <div class="kpi-card">
            <span>${localizeTerm(this, "merchelloImportExport_statProcessed", "Processed")}</span>
            <strong>${formatNumber(run.itemsProcessed, 0)} / ${formatNumber(run.totalItems, 0)}</strong>
          </div>
          <div class="kpi-card">
            <span>${localizeTerm(this, "merchelloCommon_created", "Created")}</span>
            <strong class="text-ok">${formatNumber(run.itemsCreated, 0)}</strong>
          </div>
          <div class="kpi-card">
            <span>${localizeTerm(this, "merchelloCommon_updated", "Updated")}</span>
            <strong>${formatNumber(run.itemsUpdated, 0)}</strong>
          </div>
          <div class="kpi-card">
            <span>${localizeTerm(this, "merchelloImportExport_statSkipped", "Skipped")}</span>
            <strong>${formatNumber(run.itemsSkipped, 0)}</strong>
          </div>
          <div class="kpi-card">
            <span>${localizeTerm(this, "merchelloImportExport_severityWarnings", "Warnings")}</span>
            <strong class=${run.warningCount > 0 ? "text-warn" : ""}>${formatNumber(run.warningCount, 0)}</strong>
          </div>
          <div class="kpi-card">
            <span>${localizeTerm(this, "merchelloImportExport_severityErrors", "Errors")}</span>
            <strong class=${run.errorCount > 0 ? "text-err" : ""}>${formatNumber(run.errorCount, 0)}</strong>
          </div>
        </div>

        ${run.errorMessage ? html`<div class="alert-danger" role="alert">${run.errorMessage}</div>` : nothing}

        ${!isRunning
          ? html`
              <div class="post-run-actions">
                ${run.hasRedirectMap
                  ? html`
                      <uui-button
                        label=${localizeTerm(this, "merchelloImportExport_downloadRedirectsAria", "Download 301 redirect map CSV")}
                        look="secondary"
                        @click=${() => this._downloadArtifact("redirects")}>
                        ${localizeTerm(this, "merchelloImportExport_downloadRedirectsButton", "Download 301 Redirects CSV")}
                      </uui-button>
                    `
                  : nothing}
                ${run.hasErrorReport
                  ? html`
                      <uui-button
                        label=${localizeTerm(this, "merchelloImportExport_downloadErrorCsvAria", "Download error report CSV")}
                        look="secondary"
                        @click=${() => this._downloadArtifact("errors")}>
                        ${localizeTerm(this, "merchelloImportExport_downloadErrorReportButton", "Download Error Report CSV")}
                      </uui-button>
                    `
                  : nothing}
                <uui-button
                  label=${localizeTerm(this, "merchelloImportExport_viewRunHistory", "View run history")}
                  look="secondary"
                  @click=${() => this.#studioContext?.navigateToView("history")}>
                  ${localizeTerm(this, "merchelloImportExport_viewFullHistoryButton", "View full history")}
                </uui-button>
                ${nextEntity !== null
                  ? html`
                      <uui-button
                        label=${localizeTerm(this, "merchelloImportExport_continueNextMigrationStepAria", "Continue to next migration step")}
                        look="primary"
                        color="positive"
                        @click=${() => this._startNewImport(nextEntity)}>
                        ${localizeTerm(this, "merchelloImportExport_nextStepImportButton", "Next Step: Import %0%", getEntityLabel(nextEntity))} &rarr;
                      </uui-button>
                    `
                  : html`
                      <uui-button
                        label=${localizeTerm(this, "merchelloImportExport_returnToHubAria", "Return to Migration Hub")}
                        look="primary"
                        color="positive"
                        @click=${() => this.#studioContext?.navigateToView("migration")}>
                        ${localizeTerm(this, "merchelloImportExport_backToHubButton", "Back to Store Migration Hub")}
                      </uui-button>
                    `}
              </div>
            `
          : nothing}
      </uui-box>
    `;
  }

  static override readonly styles = [
    merchelloTableStyles,
    css`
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
      margin-inline-start: auto;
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

    .dropzone.disabled {
      opacity: 0.65;
      cursor: not-allowed;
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

    .grid-table {
      font-size: var(--uui-type-small-size);
      --uui-table-cell-padding: 6px 8px;
    }

    uui-table-cell.grid-cell {
      padding: 4px;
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
      border-inline-start: 4px solid var(--uui-color-positive);
    }

    .safety-box ul {
      margin: 8px 0 0 0;
      padding-inline-start: 1.25rem;
      line-height: 1.5;
      font-size: var(--uui-type-small-size);
    }

    .ok-banner {
      padding: var(--uui-size-space-3);
      border-radius: var(--uui-border-radius);
      background: var(--uui-color-surface-alt);
      border-inline-start: 3px solid var(--uui-color-positive);
      margin: var(--uui-size-space-3) 0 0 0;
    }

    .warn-banner {
      padding: var(--uui-size-space-3);
      border-radius: var(--uui-border-radius);
      background: var(--merchello-color-warning-status-background, #8a6500);
      color: #ffffff;
      margin: var(--uui-size-space-3) 0;
      font-size: var(--uui-type-small-size);
    }

    .warn-banner ul {
      margin: var(--uui-size-space-2) 0 0 0;
      padding-inline-start: 1.25rem;
      line-height: 1.5;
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

    .revert-hint {
      margin: 0 0 var(--uui-size-space-3);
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
      background: var(--merchello-color-warning-status-background, #8a6500);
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
      inset-inline-start: 0;
      z-index: 2;
      background: var(--uui-color-surface);
      border-inline-end: 1px solid var(--uui-color-border);
    }

    uui-table-head-cell.sticky-col {
      background: var(--uui-color-surface-alt);
      z-index: 3;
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
  `,
  ];
}

export default MerchelloDataSyncImportWorkbenchElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-data-sync-import-workbench": MerchelloDataSyncImportWorkbenchElement;
  }
}
