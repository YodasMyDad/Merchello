import { html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { umbFocus } from "@umbraco-cms/backoffice/lit-element";
import { UmbModalBaseElement } from "@umbraco-cms/backoffice/modal";
import { MerchelloApi } from "@api/merchello-api.js";
import { modalLayoutStyles } from "@shared/styles/modal-layout.styles.js";
import { triggerBlobDownload } from "@shared/utils/file-download.js";
import { formatNumber } from "@shared/utils/formatting.js";
import { localizeTerm } from "@localization/utils/localize.js";
import type {
  UrlRedirectCsvImportModalData,
  UrlRedirectCsvImportModalValue,
} from "@products/modals/url-redirect-csv-import-modal.token.js";

const MAX_CSV_UPLOAD_BYTES = 2 * 1024 * 1024;
const SAMPLE_CSV_CONTENT = [
  "sourcePath,targetPath,statusCode,culture",
  "/old-product-slug,/new-product-slug,301,",
  "/seasonal-offer,/sale-collection,302,",
  "/da/gammel-frakke,/da/ny-frakke,301,da-DK",
].join("\n");

@customElement("merchello-url-redirect-csv-import-modal")
export class MerchelloUrlRedirectCsvImportModalElement extends UmbModalBaseElement<
  UrlRedirectCsvImportModalData,
  UrlRedirectCsvImportModalValue
> {
  @state() private _selectedFile: File | null = null;
  @state() private _overwriteExisting = false;
  @state() private _isDragging = false;
  @state() private _isImporting = false;
  @state() private _errorMessage: string | null = null;

  #isConnected = false;

  override connectedCallback(): void {
    super.connectedCallback();
    this.#isConnected = true;
    this._overwriteExisting = Boolean(this.data?.overwriteExistingDefault);
  }

  override disconnectedCallback(): void {
    this.#isConnected = false;
    super.disconnectedCallback();
  }

  private _triggerFilePicker(): void {
    const input = this.shadowRoot?.querySelector<HTMLInputElement>("#csv-file-input");
    if (input) {
      input.value = "";
      input.click();
    }
  }

  private _acceptFile(file: File | null | undefined): void {
    this._errorMessage = null;
    if (!file) return;

    if (file.size === 0) {
      this._selectedFile = null;
      this._errorMessage = localizeTerm(
        this,
        "merchelloSeo_csvEmptyFileError",
        "The selected CSV file is empty.",
      );
      return;
    }

    if (file.size > MAX_CSV_UPLOAD_BYTES) {
      this._selectedFile = null;
      this._errorMessage = localizeTerm(
        this,
        "merchelloSeo_csvFileTooLargeError",
        "CSV file exceeds the 2 MB maximum upload size.",
      );
      return;
    }

    this._selectedFile = file;
  }

  private _handleFileChange(e: Event): void {
    const input = e.target as HTMLInputElement;
    this._acceptFile(input.files?.[0]);
  }

  private _handleDragOver(e: DragEvent): void {
    e.preventDefault();
    this._isDragging = true;
  }

  private _handleDragLeave(): void {
    this._isDragging = false;
  }

  private _handleDrop(e: DragEvent): void {
    e.preventDefault();
    this._isDragging = false;
    const file = e.dataTransfer?.files?.[0];
    this._acceptFile(file);
  }

  private _downloadSampleCsv(): void {
    const blob = new Blob(["\uFEFF" + SAMPLE_CSV_CONTENT + "\n"], {
      type: "text/csv;charset=utf-8",
    });
    triggerBlobDownload(blob, "merchello-url-redirects-sample.csv");
  }

  private _formatFileSize(bytes: number): string {
    if (bytes < 1024) {
      return `${formatNumber(bytes)} B`;
    }
    if (bytes < 1024 * 1024) {
      return `${formatNumber(bytes / 1024, 1)} KB`;
    }
    return `${formatNumber(bytes / (1024 * 1024), 2)} MB`;
  }

  private async _handleImport(): Promise<void> {
    if (this._isImporting || !this._selectedFile) return;

    this._isImporting = true;
    this._errorMessage = null;

    const { data, error } = await MerchelloApi.importUrlRedirectsCsv(
      this._selectedFile,
      this._overwriteExisting,
    );

    if (!this.#isConnected) return;
    this._isImporting = false;

    if (error || !data) {
      this._errorMessage =
        error?.message ||
        localizeTerm(this, "merchelloSeo_failedToImportCsv", "Failed to import CSV");
      return;
    }

    this.value = { result: data };
    this.modalContext?.submit();
  }

  private _handleCancel(): void {
    this.modalContext?.reject();
  }

  override render() {
    return html`
      <umb-body-layout headline=${localizeTerm(this, "merchelloSeo_importCsvHeadline", "Import URL Redirects")}>
        <div class="modal-body">
          ${this._errorMessage
            ? html`
                <div class="error-banner" role="alert">
                  <uui-icon name="icon-alert"></uui-icon>
                  <span>${this._errorMessage}</span>
                </div>
              `
            : nothing}

          <uui-box headline=${localizeTerm(this, "merchelloSeo_csvFileHeading", "CSV File")}>
            <p class="intro">
              ${localizeTerm(
                this,
                "merchelloSeo_csvImportHelp",
                "CSV columns: sourcePath, targetPath, statusCode (301 or 302), culture (optional).",
              )}
            </p>

            <input
              id="csv-file-input"
              type="file"
              accept=".csv,text/csv"
              tabindex="-1"
              aria-hidden="true"
              class="file-input-hidden"
              @change=${this._handleFileChange} />

            <div
              class="dropzone ${this._isDragging ? "dragging" : ""} ${this._selectedFile ? "has-file" : ""}"
              @dragover=${this._handleDragOver}
              @dragleave=${this._handleDragLeave}
              @drop=${this._handleDrop}>
              <uui-icon name=${this._selectedFile ? "icon-document" : "icon-page-up"}></uui-icon>
              ${this._selectedFile
                ? html`
                    <div class="selected-file-info">
                      <strong>${this._selectedFile.name}</strong>
                      <span>${this._formatFileSize(this._selectedFile.size)}</span>
                    </div>
                  `
                : html`
                    <p class="dropzone-prompt">
                      ${localizeTerm(
                        this,
                        "merchelloSeo_csvDropzonePrompt",
                        "Drop a CSV file here or browse to upload (max 2 MB, up to 5,000 rows).",
                      )}
                    </p>
                  `}
              <div class="dropzone-actions">
                <uui-button
                  ${umbFocus()}
                  compact
                  look="secondary"
                  label=${this._selectedFile
                    ? localizeTerm(this, "merchelloSeo_csvChangeFile", "Choose another file")
                    : localizeTerm(this, "merchelloSeo_csvChooseFile", "Choose CSV file")}
                  ?disabled=${this._isImporting}
                  @click=${this._triggerFilePicker}>
                  ${this._selectedFile
                    ? localizeTerm(this, "merchelloSeo_csvChangeFile", "Choose another file")
                    : localizeTerm(this, "merchelloSeo_csvChooseFile", "Choose CSV file")}
                </uui-button>
                <uui-button
                  compact
                  look="default"
                  label=${localizeTerm(this, "merchelloSeo_csvDownloadSample", "Download sample CSV")}
                  ?disabled=${this._isImporting}
                  @click=${this._downloadSampleCsv}>
                  <uui-icon name="icon-download-alt"></uui-icon>
                  ${localizeTerm(this, "merchelloSeo_csvDownloadSample", "Download sample CSV")}
                </uui-button>
              </div>
            </div>

            <div class="option-row">
              <uui-checkbox
                ?checked=${this._overwriteExisting}
                ?disabled=${this._isImporting}
                label=${localizeTerm(this, "merchelloSeo_overwriteExisting", "Overwrite existing redirects")}
                @change=${(e: Event) => {
                  this._overwriteExisting = (e.target as HTMLInputElement).checked;
                }}>
                ${localizeTerm(this, "merchelloSeo_overwriteExisting", "Overwrite existing redirects")}
              </uui-checkbox>
              <p class="option-hint">
                ${localizeTerm(
                  this,
                  "merchelloSeo_overwriteExistingHint",
                  "When enabled, matching source paths for the active store and language are updated instead of skipped.",
                )}
              </p>
            </div>
          </uui-box>
        </div>

        <uui-button
          slot="actions"
          look="secondary"
          label=${localizeTerm(this, "merchelloCommon_cancel", "Cancel")}
          ?disabled=${this._isImporting}
          @click=${this._handleCancel}>
          ${localizeTerm(this, "merchelloCommon_cancel", "Cancel")}
        </uui-button>
        <uui-button
          slot="actions"
          look="primary"
          color="positive"
          label=${this._isImporting
            ? localizeTerm(this, "merchelloSeo_importingCsv", "Importing...")
            : localizeTerm(this, "merchelloSeo_importCsv", "Import CSV")}
          ?disabled=${this._isImporting || !this._selectedFile}
          @click=${() => void this._handleImport()}>
          ${this._isImporting
            ? localizeTerm(this, "merchelloSeo_importingCsv", "Importing...")
            : localizeTerm(this, "merchelloSeo_importCsv", "Import CSV")}
        </uui-button>
      </umb-body-layout>
    `;
  }

  static override readonly styles = [
    modalLayoutStyles,
    css`
      :host {
        --merchello-modal-min-width: 0;
        width: 100%;
      }

      .modal-body {
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-4);
      }

      .intro {
        margin: 0 0 var(--uui-size-space-4);
        font-size: var(--uui-type-small-size);
        color: var(--uui-color-text-alt);
      }

      .file-input-hidden {
        display: none;
      }

      .dropzone {
        display: flex;
        flex-direction: column;
        align-items: center;
        text-align: center;
        gap: var(--uui-size-space-3);
        padding: var(--uui-size-space-5);
        border: 2px dashed var(--uui-color-border);
        border-radius: var(--uui-border-radius);
        background: var(--uui-color-surface-alt);
        transition: border-color 120ms ease, background-color 120ms ease;
      }

      .dropzone.dragging {
        border-color: var(--uui-color-selected);
        background: color-mix(in srgb, var(--uui-color-selected) 8%, var(--uui-color-surface));
      }

      .dropzone.has-file {
        border-style: solid;
        border-color: var(--uui-color-positive);
      }

      .dropzone > uui-icon {
        font-size: 28px;
        color: var(--uui-color-text-alt);
      }

      .dropzone.has-file > uui-icon {
        color: var(--uui-color-positive);
      }

      .dropzone-prompt {
        margin: 0;
        font-size: var(--uui-type-small-size);
        color: var(--uui-color-text-alt);
        max-width: 320px;
      }

      .selected-file-info {
        display: flex;
        flex-direction: column;
        gap: 2px;
        font-size: var(--uui-type-small-size);
      }

      .selected-file-info span {
        color: var(--uui-color-text-alt);
      }

      .dropzone-actions {
        display: flex;
        flex-wrap: wrap;
        justify-content: center;
        gap: var(--uui-size-space-2);
      }

      .option-row {
        margin-top: var(--uui-size-space-4);
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-1);
      }

      .option-hint {
        margin: 0;
        padding-inline-start: 26px;
        font-size: var(--uui-type-small-size);
        color: var(--uui-color-text-alt);
      }

      .error-banner {
        display: flex;
        align-items: center;
        gap: var(--uui-size-space-2);
        padding: var(--uui-size-space-3);
        background: var(--uui-color-danger-standalone);
        color: var(--uui-color-danger-contrast);
        border-radius: var(--uui-border-radius);
        font-size: var(--uui-type-small-size);
      }
    `,
  ];
}

export default MerchelloUrlRedirectCsvImportModalElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-url-redirect-csv-import-modal": MerchelloUrlRedirectCsvImportModalElement;
  }
}
