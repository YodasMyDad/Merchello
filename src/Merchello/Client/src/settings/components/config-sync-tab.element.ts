import { LitElement, css, html, nothing, customElement, property, query, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { UMB_CONFIRM_MODAL, UMB_MODAL_MANAGER_CONTEXT, type UmbModalManagerContext } from "@umbraco-cms/backoffice/modal";
import { UMB_NOTIFICATION_CONTEXT, type UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import { MerchelloApi } from "@api/merchello-api.js";
import { triggerBlobDownload } from "@shared/utils/file-download.js";
import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import { MerchelloPermissionsController } from "@permissions/controllers/permissions.controller.js";
import { MERCHELLO_STORE_CHANGED_EVENT } from "@stores/services/active-store.store.js";
import { merchelloTableStyles } from "@shared/styles/table.styles.js";
import {
  formatDiffSummaryText,
  getDiffBadgeColor,
  type ConfigSyncDiffResultDto,
  type StoreConfigSnapshotDto,
} from "@settings/types/config-sync.types.js";
import { localizeTerm } from "@localization/utils/localize.js";

/**
 * Backoffice `Settings > Config Sync` tab (P6.1).
 * Exports deterministic zero-PII, zero-secret store configuration JSON, previews dry-run diffs
 * in a `<uui-table>`, and performs idempotent GUID/Alias upserts across Dev -> Staging -> Prod.
 */
@customElement("merchello-config-sync-tab")
export class MerchelloConfigSyncTabElement extends UmbElementMixin(LitElement) {
  @property({ type: Boolean })
  hasUnsavedSettings = false;

  @query("#config-sync-file-input")
  private _fileInput?: HTMLInputElement;

  @state()
  private _jsonText = "";

  @state()
  private _diff: ConfigSyncDiffResultDto | null = null;

  @state()
  private _isExporting = false;

  @state()
  private _isPreviewing = false;

  @state()
  private _isImporting = false;

  @state()
  private _errorMessage: string | null = null;

  #permissions = new MerchelloPermissionsController(this);
  #notificationContext?: UmbNotificationContext;
  #modalManager?: UmbModalManagerContext;

  #onStoreChanged = (): void => {
    this._jsonText = "";
    this._diff = null;
    this._errorMessage = null;
  };

  constructor() {
    super();
    this.consumeContext(UMB_NOTIFICATION_CONTEXT, (ctx) => {
      this.#notificationContext = ctx;
    });
    this.consumeContext(UMB_MODAL_MANAGER_CONTEXT, (ctx) => {
      this.#modalManager = ctx;
    });
  }

  override connectedCallback(): void {
    super.connectedCallback();
    window.addEventListener(MERCHELLO_STORE_CHANGED_EVENT, this.#onStoreChanged);
  }

  override disconnectedCallback(): void {
    window.removeEventListener(MERCHELLO_STORE_CHANGED_EVENT, this.#onStoreChanged);
    super.disconnectedCallback();
  }

  private async _handleExport(downloadFile: boolean): Promise<void> {
    this._isExporting = true;
    this._errorMessage = null;

    const { data, error } = await MerchelloApi.exportStoreConfig();
    this._isExporting = false;

    if (error || !data) {
      this._errorMessage =
        error?.message ??
        localizeTerm(
          this,
          "merchelloSettings_configSyncExportFailed",
          "Failed to export store configuration.",
        );
      return;
    }

    const formatted = JSON.stringify(data, null, 2);
    this._jsonText = formatted;
    this._diff = null;

    if (downloadFile) {
      const blob = new Blob([formatted], { type: "application/json" });
      triggerBlobDownload(blob, `merchello-${data.storeKey || "default"}-config.json`);
    }

    this.#notificationContext?.peek("positive", {
      data: {
        headline: localizeTerm(
          this,
          "merchelloSettings_configSyncExportedHeadline",
          "Store Config Exported",
        ),
        message: localizeTerm(
          this,
          "merchelloSettings_configSyncExportedMessage",
          'Exported zero-secret snapshot for store "%0%".',
          data.storeKey,
        ),
      },
    });
  }

  private _handleTriggerFileSelect(): void {
    this._fileInput?.click();
  }

  private async _handleFileSelected(e: Event): Promise<void> {
    const input = e.target as HTMLInputElement;
    const file = input.files?.[0];
    if (!file) return;

    try {
      this._jsonText = await file.text();
      this._errorMessage = null;
      this._diff = null;
    } catch {
      this._errorMessage = localizeTerm(
        this,
        "merchelloSettings_configSyncReadFileFailed",
        "Could not read selected JSON file.",
      );
    } finally {
      input.value = "";
    }
  }

  private _parseSnapshot(): StoreConfigSnapshotDto | null {
    if (!this._jsonText.trim()) {
      this._errorMessage = localizeTerm(
        this,
        "merchelloSettings_configSyncEmptyJsonError",
        "Paste or upload a Merchello store config JSON snapshot first.",
      );
      return null;
    }

    try {
      const parsed = JSON.parse(this._jsonText) as StoreConfigSnapshotDto;
      if (!parsed || typeof parsed !== "object" || !parsed.storeKey) {
        this._errorMessage = localizeTerm(
          this,
          "merchelloSettings_configSyncMissingStoreKey",
          "Invalid snapshot JSON: missing required 'storeKey' property.",
        );
        return null;
      }
      return parsed;
    } catch (err) {
      this._errorMessage =
        err instanceof Error
          ? localizeTerm(
              this,
              "merchelloSettings_configSyncInvalidJsonDetail",
              "Invalid JSON: %0%",
              err.message,
            )
          : localizeTerm(
              this,
              "merchelloSettings_configSyncInvalidJson",
              "Invalid JSON payload.",
            );
      return null;
    }
  }

  private async _handlePreviewDiff(): Promise<void> {
    const snapshot = this._parseSnapshot();
    if (!snapshot) return;

    this._isPreviewing = true;
    this._errorMessage = null;

    const { data, error } = await MerchelloApi.previewStoreConfigImport({
      snapshot,
      dryRun: true,
    });
    this._isPreviewing = false;

    if (error || !data) {
      this._errorMessage =
        error?.message ??
        localizeTerm(
          this,
          "merchelloSettings_configSyncPreviewFailed",
          "Failed to preview config sync diff.",
        );
      return;
    }

    this._diff = data;
  }

  private async _handleApplyImport(): Promise<void> {
    if (!this.#permissions.has(MERCHELLO_PERMISSIONS.settingsWrite)) {
      this._errorMessage = localizeTerm(
        this,
        "merchelloSettings_configSyncPermissionRequired",
        "Settings write permission is required to apply configuration imports.",
      );
      return;
    }

    const snapshot = this._parseSnapshot();
    if (!snapshot) return;

    if (this.#modalManager) {
      const modal = this.#modalManager.open(this, UMB_CONFIRM_MODAL, {
        data: {
          headline: localizeTerm(
            this,
            "merchelloSettings_configSyncApplyConfirmHeadline",
            "Apply Store Configuration Import",
          ),
          content: localizeTerm(
            this,
            "merchelloSettings_configSyncApplyConfirmContent",
            'Apply configuration snapshot for store "%0%"? Matching settings, tax groups, markets, statuses, return reasons, and templates will be upserted.',
            snapshot.storeKey,
          ),
          confirmLabel: localizeTerm(
            this,
            "merchelloSettings_configSyncApplyImport",
            "Apply Import",
          ),
          color: "positive",
        },
      });
      try {
        await modal.onSubmit();
      } catch {
        return;
      }
    }

    this._isImporting = true;
    this._errorMessage = null;

    const { data, error } = await MerchelloApi.importStoreConfig({
      snapshot,
      dryRun: false,
    });
    this._isImporting = false;

    if (error || !data) {
      this._errorMessage =
        error?.message ??
        localizeTerm(
          this,
          "merchelloSettings_configSyncApplyFailed",
          "Failed to apply store configuration import.",
        );
      return;
    }

    this._diff = data;
    this.dispatchEvent(
      new CustomEvent("config-imported", {
        detail: data,
        bubbles: true,
        composed: true,
      }),
    );
    this.#notificationContext?.peek("positive", {
      data: {
        headline: localizeTerm(
          this,
          "merchelloSettings_configSyncImportedHeadline",
          "Configuration Imported",
        ),
        message: formatDiffSummaryText(data),
      },
    });
  }

  private _localizeChangeType(changeType: string): string {
    switch (changeType) {
      case "Create":
        return localizeTerm(this, "merchelloSettings_configSyncChangeCreate", "Create");
      case "Update":
        return localizeTerm(this, "merchelloSettings_configSyncChangeUpdate", "Update");
      case "Unchanged":
        return localizeTerm(this, "merchelloSettings_configSyncChangeUnchanged", "Unchanged");
      default:
        return changeType;
    }
  }

  override render() {
    const canWrite = this.#permissions.has(MERCHELLO_PERMISSIONS.settingsWrite);

    return html`
      <uui-box
        headline=${localizeTerm(
          this,
          "merchelloSettings_configSyncHeadline",
          "Environment Config Sync (JSON, uSync & Umbraco Deploy)",
        )}>
        <p class="intro">
          ${localizeTerm(
            this,
            "merchelloSettings_configSyncIntroBody",
            "Export and import deterministic store configuration (Store settings, Tax Groups & Rates, Markets, Custom Order Statuses, Return Reasons, Document Templates, Email Templates, and non-secret provider metadata) safely across Dev, Staging, and Production.",
          )}
          <strong>${localizeTerm(
            this,
            "merchelloSettings_configSyncIntroStrong",
            "Customer PII, orders, invoices, and encrypted provider API secrets are never exported.",
          )}</strong>
        </p>

        ${this.hasUnsavedSettings
          ? html`
              <div class="warnings-banner" role="status">
                <uui-icon name="icon-alert"></uui-icon>
                <span>
                  ${localizeTerm(
                    this,
                    "merchelloSettings_configSyncUnsavedWarning",
                    "You have unsaved Store Settings edits. Applying a configuration import will reload settings and overwrite unsaved changes.",
                  )}
                </span>
              </div>
            `
          : nothing}

        <div class="actions-bar">
          <uui-button
            look="primary"
            label=${localizeTerm(this, "merchelloSettings_configSyncExportJsonAria", "Export JSON")}
            .state=${this._isExporting ? "waiting" : undefined}
            ?disabled=${this._isExporting}
            @click=${() => this._handleExport(false)}>
            ${localizeTerm(
              this,
              "merchelloSettings_configSyncExportToEditor",
              "Export Snapshot to Editor",
            )}
          </uui-button>
          <uui-button
            look="secondary"
            label=${localizeTerm(
              this,
              "merchelloSettings_configSyncDownloadJsonAria",
              "Download JSON File",
            )}
            ?disabled=${this._isExporting}
            @click=${() => this._handleExport(true)}>
            ${localizeTerm(this, "merchelloSettings_configSyncDownloadJson", "Download .json")}
          </uui-button>
          <uui-button
            look="secondary"
            label=${localizeTerm(this, "merchelloSettings_configSyncLoadJsonFile", "Load .json File")}
            @click=${this._handleTriggerFileSelect}>
            <uui-icon name="icon-page-up"></uui-icon>
            ${localizeTerm(this, "merchelloSettings_configSyncLoadJsonFile", "Load .json File")}
          </uui-button>
          <input
            id="config-sync-file-input"
            class="sr-only-file-input"
            type="file"
            tabindex="-1"
            aria-hidden="true"
            accept=".json,application/json"
            @change=${this._handleFileSelected}
          />
        </div>

        ${this._errorMessage
          ? html`
              <div class="error-banner" role="alert">
                <uui-icon name="icon-alert"></uui-icon>
                <span>${this._errorMessage}</span>
              </div>
            `
          : nothing}

        <div class="editor-section">
          <label class="field-label" for="config-sync-json">
            ${localizeTerm(
              this,
              "merchelloSettings_configSyncSnapshotLabel",
              "Store Configuration Snapshot JSON",
            )}
          </label>
          <textarea
            id="config-sync-json"
            class="json-textarea"
            rows="12"
            placeholder=${localizeTerm(
              this,
              "merchelloSettings_configSyncSnapshotPlaceholder",
              "Click 'Export Snapshot to Editor' or paste a store config JSON snapshot to preview a dry-run diff...",
            )}
            .value=${this._jsonText}
            @input=${(e: Event) => {
              this._jsonText = (e.target as HTMLTextAreaElement).value;
            }}></textarea>
        </div>

        <div class="actions-bar">
          <uui-button
            look="secondary"
            label=${localizeTerm(
              this,
              "merchelloSettings_configSyncPreviewDiff",
              "Preview Dry-Run Diff",
            )}
            .state=${this._isPreviewing ? "waiting" : undefined}
            ?disabled=${this._isPreviewing || !this._jsonText.trim()}
            @click=${this._handlePreviewDiff}>
            ${localizeTerm(
              this,
              "merchelloSettings_configSyncPreviewDiff",
              "Preview Dry-Run Diff",
            )}
          </uui-button>
          ${canWrite
            ? html`
                <uui-button
                  look="primary"
                  color="positive"
                  label=${localizeTerm(
                    this,
                    "merchelloSettings_configSyncApplyImport",
                    "Apply Import",
                  )}
                  .state=${this._isImporting ? "waiting" : undefined}
                  ?disabled=${this._isImporting || !this._jsonText.trim()}
                  @click=${this._handleApplyImport}>
                  ${localizeTerm(
                    this,
                    "merchelloSettings_configSyncApplyImport",
                    "Apply Import",
                  )}
                </uui-button>
              `
            : html`<span class="muted">${localizeTerm(
                this,
                "merchelloSettings_configSyncPermissionMuted",
                "Settings Write permission is required to apply imports.",
              )}</span>`}
        </div>

        ${this._diff
          ? html`
              <div class="diff-section">
                <div class="diff-summary">
                  <strong>${formatDiffSummaryText(this._diff)}</strong>
                </div>
                ${this._diff.warnings && this._diff.warnings.length > 0
                  ? html`
                      <div class="warnings-banner" role="status">
                        <strong>${localizeTerm(this, "merchelloSettings_configSyncWarningsLabel", "Warnings:")}</strong>
                        <ul>
                          ${this._diff.warnings.map((w) => html`<li>${w}</li>`)}
                        </ul>
                      </div>
                    `
                  : nothing}
                <div class="table-container">
                  <uui-table>
                    <uui-table-head>
                      <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_type", "Type")}</uui-table-head-cell>
                      <uui-table-head-cell>${localizeTerm(this, "merchelloSettings_configSyncColItem", "Item")}</uui-table-head-cell>
                      <uui-table-head-cell>${localizeTerm(this, "merchelloSettings_configSyncColAction", "Action")}</uui-table-head-cell>
                      <uui-table-head-cell>${localizeTerm(this, "merchelloSettings_configSyncColSummary", "Summary")}</uui-table-head-cell>
                    </uui-table-head>
                    ${this._diff.items.map(
                      (item) => html`
                        <uui-table-row>
                          <uui-table-cell>${item.entityType}</uui-table-cell>
                          <uui-table-cell>
                            <div><strong>${item.displayName || item.entityKey}</strong></div>
                            <small class="muted">${item.entityKey}</small>
                          </uui-table-cell>
                          <uui-table-cell>
                            <uui-tag color=${getDiffBadgeColor(item.changeType)} look="secondary">
                              ${this._localizeChangeType(item.changeType)}
                            </uui-tag>
                          </uui-table-cell>
                          <uui-table-cell>${item.summary ?? "—"}</uui-table-cell>
                        </uui-table-row>
                      `,
                    )}
                  </uui-table>
                </div>
              </div>
            `
          : nothing}
      </uui-box>
    `;
  }

  static override styles = [
    merchelloTableStyles,
    css`
    :host {
      display: block;
    }
    .intro {
      margin: 0 0 var(--uui-size-space-4);
      color: var(--uui-color-text-alt);
      line-height: 1.5;
    }
    .actions-bar {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-3);
      flex-wrap: wrap;
      margin-bottom: var(--uui-size-space-4);
    }
    .sr-only-file-input {
      position: absolute;
      width: 1px;
      height: 1px;
      padding: 0;
      margin: -1px;
      overflow: hidden;
      clip: rect(0, 0, 0, 0);
      white-space: nowrap;
      border: 0;
    }
    .editor-section {
      margin-bottom: var(--uui-size-space-4);
    }
    .field-label {
      display: block;
      font-weight: 600;
      margin-bottom: var(--uui-size-space-2);
    }
    .json-textarea {
      width: 100%;
      box-sizing: border-box;
      font-family: var(--uui-font-monospace, monospace);
      font-size: 12px;
      padding: var(--uui-size-space-3);
      border: 1px solid var(--uui-color-border);
      border-radius: var(--uui-border-radius);
      background: var(--uui-color-surface);
      color: var(--uui-color-text);
      resize: vertical;
    }
    .error-banner {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
      padding: var(--uui-size-space-3);
      margin-bottom: var(--uui-size-space-4);
      border-radius: var(--uui-border-radius);
      background: var(--uui-color-danger-standalone);
      color: var(--uui-color-danger-contrast);
    }
    .diff-section {
      margin-top: var(--uui-size-space-4);
    }
    .diff-summary {
      margin-bottom: var(--uui-size-space-3);
    }
    .warnings-banner {
      padding: var(--uui-size-space-3);
      margin-bottom: var(--uui-size-space-3);
      border-radius: var(--uui-border-radius);
      border: 1px solid var(--uui-color-warning-standalone);
      background: var(--uui-color-surface-alt);
    }
    .warnings-banner ul {
      margin: var(--uui-size-space-2) 0 0;
      padding-inline-start: 18px;
    }
    .muted {
      color: var(--uui-color-text-alt);
      font-size: var(--uui-type-small-size);
    }
  `,
  ];
}

declare global {
  interface HTMLElementTagNameMap {
    "merchello-config-sync-tab": MerchelloConfigSyncTabElement;
  }
}
