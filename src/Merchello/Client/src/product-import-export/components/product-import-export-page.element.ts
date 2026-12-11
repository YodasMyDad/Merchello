import { LitElement, css, html, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, query, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import { MerchelloApi } from "@api/merchello-api.js";
import { formatNumber } from "@shared/utils/formatting.js";
import {
  ProductSyncProfile,
  ProductSyncIssueSeverity,
  type ProductImportValidationDto,
} from "@product-import-export/types/product-import-export.types.js";
import type { MerchelloProductSyncRunsListElement } from "@product-import-export/components/product-sync-runs-list.element.js";
import "@product-import-export/components/product-sync-runs-list.element.js";
import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import { MerchelloPermissionsController } from "@permissions/controllers/permissions.controller.js";
import { localizeTerm } from "@localization/utils/localize.js";

@customElement("merchello-product-import-export-page")
export class MerchelloProductImportExportPageElement extends UmbElementMixin(LitElement) {
  @state() private _importProfile = ProductSyncProfile.ShopifyStrict;
  @state() private _exportProfile = ProductSyncProfile.ShopifyStrict;
  @state() private _continueOnImageFailure = false;

  @state() private _selectedFile: File | null = null;
  @state() private _validationResult: ProductImportValidationDto | null = null;
  @state() private _validationError: string | null = null;

  @state() private _isValidating = false;
  @state() private _isStartingImport = false;
  @state() private _isStartingExport = false;

  @query("merchello-product-sync-runs-list")
  private _runsList?: MerchelloProductSyncRunsListElement;

  #notificationContext?: UmbNotificationContext;
  #permissions = new MerchelloPermissionsController(this);
  #isConnected = false;

  private get _canWriteCatalog(): boolean {
    return this.#permissions.has(MERCHELLO_PERMISSIONS.catalogWrite);
  }

  constructor() {
    super();
    this.consumeContext(UMB_NOTIFICATION_CONTEXT, (context) => {
      this.#notificationContext = context;
    });
  }

  override connectedCallback(): void {
    super.connectedCallback();
    this.#isConnected = true;
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    this.#isConnected = false;
  }

  private _notify(type: "positive" | "warning" | "danger", headline: string, message: string): void {
    this.#notificationContext?.peek(type, {
      data: {
        headline,
        message,
      },
    });
  }

  private _handleFileChange(event: Event): void {
    const input = event.target as HTMLInputElement;
    this._selectedFile = input.files?.[0] ?? null;
    this._validationResult = null;
    this._validationError = null;
  }

  private _formatFileSize(bytes: number): string {
    if (bytes < 1024) {
      return `${bytes} B`;
    }

    const kb = bytes / 1024;
    if (kb < 1024) {
      return `${formatNumber(kb, 1)} KB`;
    }

    return `${formatNumber(kb / 1024, 1)} MB`;
  }

  private async _validateImport(): Promise<void> {
    if (!this._canWriteCatalog) {
      return;
    }
    if (!this._selectedFile) {
      this._validationError = localizeTerm(this, "merchelloImportExport_selectCsvBeforeValidating", "Select a CSV file before validating.");
      return;
    }

    this._isValidating = true;
    this._validationError = null;
    this._validationResult = null;

    const { data, error } = await MerchelloApi.validateProductImport(this._selectedFile, {
      profile: this._importProfile,
      maxIssues: null,
    });

    if (!this.#isConnected) return;

    this._isValidating = false;

    if (error || !data) {
      this._validationError = error?.message ?? localizeTerm(this, "merchelloImportExport_validationFailedMessage", "Validation failed.");
      return;
    }

    this._validationResult = data;

    if (data.errorCount > 0) {
      this._notify(
        "warning",
        localizeTerm(this, "merchelloImportExport_validationWithErrorsHeadline", "Validation completed with errors"),
        data.errorCount === 1
          ? localizeTerm(this, "merchelloImportExport_validationErrorsFoundSingular", "%0% error found. Fix errors before starting import.", data.errorCount)
          : localizeTerm(this, "merchelloImportExport_validationErrorsFoundPlural", "%0% errors found. Fix errors before starting import.", data.errorCount)
      );
      return;
    }

    this._notify(
      "positive",
      localizeTerm(this, "merchelloImportExport_validationPassedHeadline", "Validation passed"),
      localizeTerm(
        this,
        "merchelloImportExport_validationPassedSummary",
        "Validated %0% rows across %1% handles.",
        data.rowCount,
        data.distinctHandleCount,
      )
    );
  }

  private async _startImport(): Promise<void> {
    if (!this._canWriteCatalog) {
      return;
    }
    if (!this._selectedFile) {
      this._notify(
        "warning",
        localizeTerm(this, "merchelloImportExport_noFileSelectedHeadline", "No file selected"),
        localizeTerm(this, "merchelloImportExport_selectCsvBeforeImport", "Select a CSV file before starting import."),
      );
      return;
    }

    if (!this._validationResult) {
      this._notify(
        "warning",
        localizeTerm(this, "merchelloImportExport_validateFirstHeadline", "Validate first"),
        localizeTerm(this, "merchelloImportExport_runValidationBeforeImport", "Run validation before starting the import."),
      );
      return;
    }

    if (this._validationResult.errorCount > 0) {
      this._notify(
        "warning",
        localizeTerm(this, "merchelloImportExport_validationErrorsRemainHeadline", "Validation errors remain"),
        localizeTerm(this, "merchelloImportExport_fixValidationErrorsBeforeImport", "Fix validation errors before starting import."),
      );
      return;
    }

    this._isStartingImport = true;

    const { data, error } = await MerchelloApi.startProductImport(this._selectedFile, {
      profile: this._importProfile,
      continueOnImageFailure: this._continueOnImageFailure,
      maxIssues: null,
    });

    if (!this.#isConnected) return;

    this._isStartingImport = false;

    if (error || !data) {
      this._notify(
        "danger",
        localizeTerm(this, "merchelloImportExport_importQueueFailedHeadline", "Import queue failed"),
        error?.message ?? localizeTerm(this, "merchelloImportExport_unableToStartImport", "Unable to start import run."),
      );
      return;
    }

    this._notify(
      "positive",
      localizeTerm(this, "merchelloImportExport_importQueuedHeadline", "Import queued"),
      localizeTerm(
        this,
        "merchelloImportExport_importQueuedMessage",
        "Import run %0% has been queued and will be processed in the background.",
        data.id,
      )
    );
    await this._runsList?.reload();
  }

  private async _startExport(): Promise<void> {
    if (!this._canWriteCatalog) {
      return;
    }
    this._isStartingExport = true;

    const { data, error } = await MerchelloApi.startProductExport({
      profile: this._exportProfile,
    });

    if (!this.#isConnected) return;

    this._isStartingExport = false;

    if (error || !data) {
      this._notify(
        "danger",
        localizeTerm(this, "merchelloImportExport_exportQueueFailedHeadline", "Export queue failed"),
        error?.message ?? localizeTerm(this, "merchelloImportExport_unableToStartExport", "Unable to start export run."),
      );
      return;
    }

    this._notify(
      "positive",
      localizeTerm(this, "merchelloImportExport_exportQueuedHeadline", "Export queued"),
      localizeTerm(
        this,
        "merchelloImportExport_exportQueuedMessage",
        "Export run %0% has been queued and will be processed in the background.",
        data.id,
      )
    );
    await this._runsList?.reload();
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

  private _getSeverityColor(severity: ProductSyncIssueSeverity): "default" | "warning" | "danger" {
    if (severity === ProductSyncIssueSeverity.Error) {
      return "danger";
    }

    if (severity === ProductSyncIssueSeverity.Warning) {
      return "warning";
    }

    return "default";
  }

  private _renderValidationBlock(): unknown {
    if (this._validationError) {
      return html`
        <div class="error-banner">
          <uui-icon name="icon-alert"></uui-icon>
          <span>${this._validationError}</span>
        </div>
      `;
    }

    if (!this._validationResult) {
      return nothing;
    }

    return html`
      <uui-box headline=${localizeTerm(this, "merchelloImportExport_validationResultsHeadline", "Validation Results")} class="section">
        <div class="validation-summary">
          <span>
            ${this._validationResult.rowCount === 1
              ? localizeTerm(this, "merchelloImportExport_rowCountSingular", "%0% row", this._validationResult.rowCount)
              : localizeTerm(this, "merchelloImportExport_rowCountPlural", "%0% rows", this._validationResult.rowCount)}
          </span>
          <span>
            ${this._validationResult.distinctHandleCount === 1
              ? localizeTerm(this, "merchelloImportExport_handleCountSingular", "%0% handle", this._validationResult.distinctHandleCount)
              : localizeTerm(this, "merchelloImportExport_handleCountPlural", "%0% handles", this._validationResult.distinctHandleCount)}
          </span>
          <span>
            ${this._validationResult.warningCount === 1
              ? localizeTerm(this, "merchelloImportExport_warningCountSingular", "%0% warning", this._validationResult.warningCount)
              : localizeTerm(this, "merchelloImportExport_warningCountPlural", "%0% warnings", this._validationResult.warningCount)}
          </span>
          <span>
            ${this._validationResult.errorCount === 1
              ? localizeTerm(this, "merchelloImportExport_errorCountSingular", "%0% error", this._validationResult.errorCount)
              : localizeTerm(this, "merchelloImportExport_errorCountPlural", "%0% errors", this._validationResult.errorCount)}
          </span>
        </div>

        ${this._validationResult.issues.length > 0
          ? html`
              <div class="table-wrap">
                <uui-table>
                  <uui-table-head>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloImportExport_columnSeverity", "Severity")}</uui-table-head-cell>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloImportExport_columnRow", "Row")}</uui-table-head-cell>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloImportExport_columnField", "Field")}</uui-table-head-cell>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloImportExport_columnMessage", "Message")}</uui-table-head-cell>
                  </uui-table-head>
                  ${this._validationResult.issues.map(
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
            `
          : html`<p class="helper-text">${localizeTerm(this, "merchelloImportExport_noIssuesFound", "No issues found.")}</p>`}
      </uui-box>
    `;
  }

  override render() {
    const canWriteCatalog = this._canWriteCatalog;
    const canStartImport = canWriteCatalog &&
      this._selectedFile !== null &&
      this._validationResult !== null &&
      this._validationResult.errorCount === 0 &&
      !this._isValidating &&
      !this._isStartingImport;

    return html`
      <umb-body-layout header-fit-height main-no-padding>
        <div class="container">
          <uui-box headline=${localizeTerm(this, "merchelloImportExport_importProductsHeadline", "Import Products")} class="section">
            <div class="form-grid">
              <umb-property-layout
                label=${localizeTerm(this, "merchelloImportExport_profileLabel", "Profile")}
                description=${localizeTerm(
                  this,
                  "merchelloImportExport_importProfileDesc",
                  "Shopify Strict is Shopify-compatible. Merchello Extended includes custom columns for round-trips.",
                )}>
                <uui-select
                  slot="editor"
                  label=${localizeTerm(this, "merchelloImportExport_importProfileAria", "Import profile")}
                  .options=${[
                    {
                      name: localizeTerm(this, "merchelloImportExport_profileShopifyStrict", "Shopify Strict"),
                      value: String(ProductSyncProfile.ShopifyStrict),
                      selected: this._importProfile === ProductSyncProfile.ShopifyStrict,
                    },
                    {
                      name: localizeTerm(this, "merchelloImportExport_profileMerchelloExtended", "Merchello Extended"),
                      value: String(ProductSyncProfile.MerchelloExtended),
                      selected: this._importProfile === ProductSyncProfile.MerchelloExtended,
                    },
                  ]}
                  @change=${(event: Event) => {
                    this._importProfile = parseInt((event.target as HTMLSelectElement).value, 10) as ProductSyncProfile;
                    this._validationResult = null;
                    this._validationError = null;
                  }}>
                </uui-select>
              </umb-property-layout>

              <umb-property-layout
                label=${localizeTerm(this, "merchelloImportExport_csvFileLabel", "CSV File")}
                description=${localizeTerm(
                  this,
                  "merchelloImportExport_csvFileDesc",
                  "Upload a Shopify-compatible CSV file. Validation runs before import can start.",
                )}>
                <input
                  slot="editor"
                  class="file-input"
                  type="file"
                  accept=".csv,text/csv"
                  aria-label=${localizeTerm(this, "merchelloImportExport_csvFileUploadAria", "CSV file upload")}
                  @change=${this._handleFileChange} />
                ${this._selectedFile
                  ? html`<p class="helper-text">${this._selectedFile.name} (${this._formatFileSize(this._selectedFile.size)})</p>`
                  : nothing}
              </umb-property-layout>

              <umb-property-layout
                label=${localizeTerm(this, "merchelloImportExport_optionsLabel", "Options")}
                description=${localizeTerm(
                  this,
                  "merchelloImportExport_continueOnImageFailureDesc",
                  "Continue importing products when image downloads fail. Failures are logged as warnings.",
                )}>
                <uui-toggle
                  slot="editor"
                  label=${localizeTerm(this, "merchelloImportExport_continueOnImageFailureShort", "Continue on image failure")}
                  .checked=${this._continueOnImageFailure}
                  @change=${(event: Event) => {
                    this._continueOnImageFailure = (event.target as HTMLInputElement).checked;
                  }}>
                </uui-toggle>
              </umb-property-layout>
            </div>

            <div class="actions">
              <uui-button
                look="secondary"
                label=${localizeTerm(this, "merchelloImportExport_validateImportFileAria", "Validate import file")}
                ?disabled=${!canWriteCatalog || !this._selectedFile || this._isValidating || this._isStartingImport}
                @click=${this._validateImport}>
                <uui-icon name=${this._isValidating ? "icon-hourglass" : "icon-search"}></uui-icon>
                ${this._isValidating
                  ? localizeTerm(this, "merchelloImportExport_validating", "Validating...")
                  : localizeTerm(this, "merchelloImportExport_validateButton", "Validate")}
              </uui-button>
              <uui-button
                look="primary"
                color="positive"
                label=${localizeTerm(this, "merchelloImportExport_startImportButton", "Start import")}
                ?disabled=${!canStartImport}
                @click=${this._startImport}>
                <uui-icon name=${this._isStartingImport ? "icon-hourglass" : "icon-cloud-upload"}></uui-icon>
                ${this._isStartingImport
                  ? localizeTerm(this, "merchelloImportExport_starting", "Starting...")
                  : localizeTerm(this, "merchelloImportExport_startImportButton", "Start import")}
              </uui-button>
            </div>

            ${this._selectedFile && !this._validationResult
              ? html`<p class="helper-text action-hint">
                  ${localizeTerm(this, "merchelloImportExport_validateBeforeImportHint", "Validate this file before starting import.")}
                </p>`
              : nothing}
            ${this._validationResult && this._validationResult.errorCount > 0
              ? html`<p class="helper-text action-hint error-text">
                  ${localizeTerm(this, "merchelloImportExport_resolveErrorsBeforeImportHint", "Resolve validation errors before starting import.")}
                </p>`
              : nothing}
          </uui-box>

          ${this._renderValidationBlock()}

          <uui-box headline=${localizeTerm(this, "merchelloImportExport_exportProductsHeadline", "Export Products")} class="section">
            <div class="form-grid">
              <umb-property-layout
                label=${localizeTerm(this, "merchelloImportExport_profileLabel", "Profile")}
                description=${localizeTerm(
                  this,
                  "merchelloImportExport_exportProfileDesc",
                  "Choose Shopify Strict for Shopify import compatibility, or Merchello Extended for full Merchello metadata.",
                )}>
                <uui-select
                  slot="editor"
                  label=${localizeTerm(this, "merchelloImportExport_exportProfileAria", "Export profile")}
                  .options=${[
                    {
                      name: localizeTerm(this, "merchelloImportExport_profileShopifyStrict", "Shopify Strict"),
                      value: String(ProductSyncProfile.ShopifyStrict),
                      selected: this._exportProfile === ProductSyncProfile.ShopifyStrict,
                    },
                    {
                      name: localizeTerm(this, "merchelloImportExport_profileMerchelloExtended", "Merchello Extended"),
                      value: String(ProductSyncProfile.MerchelloExtended),
                      selected: this._exportProfile === ProductSyncProfile.MerchelloExtended,
                    },
                  ]}
                  @change=${(event: Event) => {
                    this._exportProfile = parseInt((event.target as HTMLSelectElement).value, 10) as ProductSyncProfile;
                  }}>
                </uui-select>
              </umb-property-layout>
            </div>

            <div class="actions">
              <uui-button
                look="primary"
                color="positive"
                label=${localizeTerm(this, "merchelloImportExport_startExportButton", "Start export")}
                ?disabled=${!canWriteCatalog || this._isStartingExport}
                @click=${this._startExport}>
                <uui-icon name=${this._isStartingExport ? "icon-hourglass" : "icon-page-up"}></uui-icon>
                ${this._isStartingExport
                  ? localizeTerm(this, "merchelloImportExport_starting", "Starting...")
                  : localizeTerm(this, "merchelloImportExport_startExportButton", "Start export")}
              </uui-button>
            </div>
          </uui-box>

          <merchello-product-sync-runs-list></merchello-product-sync-runs-list>
        </div>
      </umb-body-layout>
    `;
  }

  static override styles = css`
    :host {
      display: block;
      height: 100%;
      background: var(--uui-color-background);
    }

    .container {
      max-width: 100%;
      padding: var(--uui-size-layout-1);
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-4);
    }

    .section {
      margin: 0;
    }

    .form-grid {
      display: grid;
      gap: var(--uui-size-space-4);
    }

    .file-input {
      width: 100%;
      padding: var(--uui-size-space-2);
      border: 1px solid var(--uui-color-border);
      border-radius: var(--uui-border-radius);
      background: var(--uui-color-surface);
    }

    .helper-text {
      margin: var(--uui-size-space-2) 0 0;
      color: var(--uui-color-text-alt);
      font-size: 0.8125rem;
    }

    .actions {
      margin-top: var(--uui-size-space-4);
      display: flex;
      gap: var(--uui-size-space-2);
      flex-wrap: wrap;
    }

    .actions uui-button uui-icon {
      margin-inline-end: var(--uui-size-space-1);
    }

    .warning-tag {
      --uui-color-warning: var(--merchello-color-warning-status-background, #8a6500);
      --uui-color-warning-contrast: #fff;
    }

    .validation-summary {
      display: flex;
      gap: var(--uui-size-space-4);
      flex-wrap: wrap;
      margin-bottom: var(--uui-size-space-3);
      font-weight: 600;
    }

    .table-wrap {
      border: 1px solid var(--uui-color-border);
      border-radius: var(--uui-border-radius);
      overflow-x: auto;
    }

    uui-table {
      width: 100%;
    }

    .error-banner {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
      padding: var(--uui-size-space-4);
      border-radius: var(--uui-border-radius);
      background: var(--uui-color-danger-standalone);
      color: var(--uui-color-danger-contrast);
    }

    .action-hint {
      margin-top: var(--uui-size-space-3);
    }

    .error-text {
      color: var(--uui-color-danger-emphasis);
    }
  `;
}

export default MerchelloProductImportExportPageElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-product-import-export-page": MerchelloProductImportExportPageElement;
  }
}
