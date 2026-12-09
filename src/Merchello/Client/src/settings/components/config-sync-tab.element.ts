import { LitElement, css, html, nothing, customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { UMB_CONFIRM_MODAL, UMB_MODAL_MANAGER_CONTEXT, type UmbModalManagerContext } from "@umbraco-cms/backoffice/modal";
import { UMB_NOTIFICATION_CONTEXT, type UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import { MerchelloApi } from "@api/merchello-api.js";
import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import { MerchelloPermissionsController } from "@permissions/controllers/permissions.controller.js";
import { MERCHELLO_STORE_CHANGED_EVENT } from "@stores/services/active-store.store.js";
import {
  formatDiffSummaryText,
  getDiffBadgeColor,
  type ConfigSyncDiffResultDto,
  type StoreConfigSnapshotDto,
} from "@settings/types/config-sync.types.js";

/**
 * Backoffice `Settings > Config Sync` tab (P6.1).
 * Exports deterministic zero-PII, zero-secret store configuration JSON, previews dry-run diffs
 * in a `<uui-table>`, and performs idempotent GUID/Alias upserts across Dev -> Staging -> Prod.
 */
@customElement("merchello-config-sync-tab")
export class MerchelloConfigSyncTabElement extends UmbElementMixin(LitElement) {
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
      this._errorMessage = error?.message ?? "Failed to export store configuration.";
      return;
    }

    const formatted = JSON.stringify(data, null, 2);
    this._jsonText = formatted;
    this._diff = null;

    if (downloadFile) {
      const blob = new Blob([formatted], { type: "application/json" });
      const url = URL.createObjectURL(blob);
      const a = document.createElement("a");
      a.href = url;
      a.download = `merchello-${data.storeKey || "default"}-config.json`;
      a.click();
      URL.revokeObjectURL(url);
    }

    this.#notificationContext?.peek("positive", {
      data: {
        headline: "Store Config Exported",
        message: `Exported zero-secret snapshot for store "${data.storeKey}".`,
      },
    });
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
      this._errorMessage = "Could not read selected JSON file.";
    }
  }

  private _parseSnapshot(): StoreConfigSnapshotDto | null {
    if (!this._jsonText.trim()) {
      this._errorMessage = "Paste or upload a Merchello store config JSON snapshot first.";
      return null;
    }

    try {
      const parsed = JSON.parse(this._jsonText) as StoreConfigSnapshotDto;
      if (!parsed || typeof parsed !== "object" || !parsed.storeKey) {
        this._errorMessage = "Invalid snapshot JSON: missing required 'storeKey' property.";
        return null;
      }
      return parsed;
    } catch (err) {
      this._errorMessage = err instanceof Error ? `Invalid JSON: ${err.message}` : "Invalid JSON payload.";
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
      this._errorMessage = error?.message ?? "Failed to preview config sync diff.";
      return;
    }

    this._diff = data;
  }

  private async _handleApplyImport(): Promise<void> {
    if (!this.#permissions.has(MERCHELLO_PERMISSIONS.settingsWrite)) {
      this._errorMessage = "Settings write permission is required to apply configuration imports.";
      return;
    }

    const snapshot = this._parseSnapshot();
    if (!snapshot) return;

    if (this.#modalManager) {
      const modal = this.#modalManager.open(this, UMB_CONFIRM_MODAL, {
        data: {
          headline: "Apply Store Configuration Import",
          content: `Apply configuration snapshot for store "${snapshot.storeKey}"? Matching settings, tax groups, markets, statuses, and templates will be upserted.`,
          confirmLabel: "Apply Import",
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
      this._errorMessage = error?.message ?? "Failed to apply store configuration import.";
      return;
    }

    this._diff = data;
    this.#notificationContext?.peek("positive", {
      data: {
        headline: "Configuration Imported",
        message: formatDiffSummaryText(data),
      },
    });
  }

  override render() {
    const canWrite = this.#permissions.has(MERCHELLO_PERMISSIONS.settingsWrite);

    return html`
      <uui-box headline="Environment Config Sync (JSON, uSync &amp; Umbraco Deploy)">
        <p class="intro">
          Export and import deterministic store configuration (Store settings, Tax Groups &amp; Rates, Markets,
          Custom Order Statuses, Document Templates, Email Templates, and non-secret provider metadata) safely across
          Dev, Staging, and Production. <strong>Customer PII, orders, invoices, and encrypted provider API secrets are never exported.</strong>
        </p>

        <div class="actions-bar">
          <uui-button
            look="primary"
            label="Export JSON"
            .state=${this._isExporting ? "waiting" : undefined}
            ?disabled=${this._isExporting}
            @click=${() => this._handleExport(false)}>
            Export Snapshot to Editor
          </uui-button>
          <uui-button
            look="secondary"
            label="Download JSON File"
            ?disabled=${this._isExporting}
            @click=${() => this._handleExport(true)}>
            Download .json
          </uui-button>
          <label class="file-upload-btn">
            <span>Load .json File</span>
            <input type="file" accept=".json,application/json" @change=${this._handleFileSelected} />
          </label>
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
          <label class="field-label" for="config-sync-json">Store Configuration Snapshot JSON</label>
          <textarea
            id="config-sync-json"
            class="json-textarea"
            rows="12"
            placeholder="Click 'Export Snapshot to Editor' or paste a store config JSON snapshot to preview a dry-run diff..."
            .value=${this._jsonText}
            @input=${(e: Event) => {
              this._jsonText = (e.target as HTMLTextAreaElement).value;
            }}></textarea>
        </div>

        <div class="actions-bar">
          <uui-button
            look="secondary"
            label="Preview Dry-Run Diff"
            .state=${this._isPreviewing ? "waiting" : undefined}
            ?disabled=${this._isPreviewing || !this._jsonText.trim()}
            @click=${this._handlePreviewDiff}>
            Preview Dry-Run Diff
          </uui-button>
          ${canWrite
            ? html`
                <uui-button
                  look="primary"
                  color="positive"
                  label="Apply Import"
                  .state=${this._isImporting ? "waiting" : undefined}
                  ?disabled=${this._isImporting || !this._jsonText.trim()}
                  @click=${this._handleApplyImport}>
                  Apply Import
                </uui-button>
              `
            : html`<span class="muted">Settings Write permission is required to apply imports.</span>`}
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
                        <strong>Warnings:</strong>
                        <ul>
                          ${this._diff.warnings.map((w) => html`<li>${w}</li>`)}
                        </ul>
                      </div>
                    `
                  : nothing}
                <uui-table>
                  <uui-table-head>
                    <uui-table-head-cell>Type</uui-table-head-cell>
                    <uui-table-head-cell>Item</uui-table-head-cell>
                    <uui-table-head-cell>Action</uui-table-head-cell>
                    <uui-table-head-cell>Summary</uui-table-head-cell>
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
                            ${item.changeType}
                          </uui-tag>
                        </uui-table-cell>
                        <uui-table-cell>${item.summary ?? "—"}</uui-table-cell>
                      </uui-table-row>
                    `,
                  )}
                </uui-table>
              </div>
            `
          : nothing}
      </uui-box>
    `;
  }

  static override styles = css`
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
    .file-upload-btn {
      display: inline-flex;
      align-items: center;
      padding: 6px 12px;
      border-radius: var(--uui-border-radius);
      border: 1px solid var(--uui-color-border-emphasis);
      background: var(--uui-color-surface-alt);
      cursor: pointer;
      font-size: var(--uui-type-small-size);
      font-weight: 600;
    }
    .file-upload-btn input {
      display: none;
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
      padding-left: 18px;
    }
    .muted {
      color: var(--uui-color-text-alt);
      font-size: var(--uui-type-small-size);
    }
  `;
}

declare global {
  interface HTMLElementTagNameMap {
    "merchello-config-sync-tab": MerchelloConfigSyncTabElement;
  }
}
