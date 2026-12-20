import { LitElement, css, html, nothing, customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { UMB_CONFIRM_MODAL, UMB_MODAL_MANAGER_CONTEXT } from "@umbraco-cms/backoffice/modal";
import type { UmbModalManagerContext } from "@umbraco-cms/backoffice/modal";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import { MerchelloApi } from "@api/merchello-api.js";
import {
  DocumentOutputFormat,
  DocumentTemplateType,
  PdfPageSize,
  type DocumentTemplateDto,
} from "@orders/types/order.types.js";
import {
  MERCHELLO_DOCUMENT_TEMPLATE_MODAL,
  type DocumentTemplateModalTab,
} from "@settings/modals/document-template-modal.token.js";
import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import { MerchelloPermissionsController } from "@permissions/controllers/permissions.controller.js";
import { MERCHELLO_STORE_CHANGED_EVENT } from "@stores/services/active-store.store.js";
import { merchelloTableStyles } from "@shared/styles/table.styles.js";
import { badgeStyles } from "@shared/styles/badge.styles.js";
import { localizeTerm } from "@localization/utils/localize.js";

@customElement("merchello-document-templates-tab")
export class MerchelloDocumentTemplatesTabElement extends UmbElementMixin(LitElement) {
  #permissions = new MerchelloPermissionsController(this);
  #modalManager?: UmbModalManagerContext;
  #notificationContext?: UmbNotificationContext;
  #isConnected = false;
  #loadRequestId = 0;

  @state() private _templates: DocumentTemplateDto[] = [];
  @state() private _isLoading = true;
  @state() private _errorMessage: string | null = null;

  #onStoreChanged = (): void => {
    void this._loadTemplates();
  };

  constructor() {
    super();
    this.consumeContext(UMB_MODAL_MANAGER_CONTEXT, (ctx) => {
      this.#modalManager = ctx;
    });
    this.consumeContext(UMB_NOTIFICATION_CONTEXT, (ctx) => {
      this.#notificationContext = ctx;
    });
  }

  override connectedCallback(): void {
    super.connectedCallback();
    this.#isConnected = true;
    window.addEventListener(MERCHELLO_STORE_CHANGED_EVENT, this.#onStoreChanged);
    void this._loadTemplates();
  }

  override disconnectedCallback(): void {
    this.#isConnected = false;
    window.removeEventListener(MERCHELLO_STORE_CHANGED_EVENT, this.#onStoreChanged);
    super.disconnectedCallback();
  }

  private get _canWrite(): boolean {
    return this.#permissions.has(MERCHELLO_PERMISSIONS.settingsWrite);
  }

  private async _loadTemplates(): Promise<void> {
    const requestId = ++this.#loadRequestId;
    this._isLoading = true;
    this._errorMessage = null;
    const { data, error } = await MerchelloApi.getDocumentTemplates();
    if (!this.#isConnected || requestId !== this.#loadRequestId) return;
    if (error) {
      this._errorMessage =
        error.message ||
        localizeTerm(
          this,
          "merchelloSettings_docTemplatesLoadError",
          "Failed to load document templates.",
        );
      this.#notificationContext?.peek("danger", {
        data: { headline: localizeTerm(this, "merchelloStatus_error", "Error"), message: this._errorMessage },
      });
    } else if (data) {
      this._templates = data;
    }
    this._isLoading = false;
  }

  private async _openCustomizerModal(
    template?: DocumentTemplateDto,
    initialTab: DocumentTemplateModalTab = "settings",
  ): Promise<void> {
    const modal = this.#modalManager?.open(this, MERCHELLO_DOCUMENT_TEMPLATE_MODAL, {
      data: {
        template,
        readOnly: !this._canWrite,
        initialTab,
      },
    });
    try {
      const value = await modal?.onSubmit();
      if (this.#isConnected && value?.isSaved) {
        await this._loadTemplates();
      }
    } catch {
      // Modal closed without saving
    }
  }

  private async _resetBuiltInTemplate(template: DocumentTemplateDto): Promise<void> {
    if (!this._canWrite || !template.isBuiltIn || !template.isCustomized) return;
    const modal = this.#modalManager?.open(this, UMB_CONFIRM_MODAL, {
      data: {
        headline: localizeTerm(
          this,
          "merchelloSettings_resetDocTemplateHeadline",
          "Reset Built-in Template",
        ),
        content: localizeTerm(
          this,
          "merchelloSettings_resetDocTemplateContent",
          'Reset "%0%" back to default Merchello layout and branding settings?',
          template.name,
        ),
        confirmLabel: localizeTerm(this, "merchelloSettings_resetToDefault", "Reset to Default"),
        color: "danger",
      },
    });
    try {
      await modal?.onSubmit();
    } catch {
      return;
    }

    const { error } = await MerchelloApi.resetDocumentTemplate(template.alias);
    if (!this.#isConnected) return;
    if (error) {
      this.#notificationContext?.peek("danger", {
        data: { headline: localizeTerm(this, "merchelloStatus_error", "Error"), message: error.message },
      });
      return;
    }

    this.#notificationContext?.peek("positive", {
      data: {
        headline: localizeTerm(this, "merchelloSettings_resetDoneHeadline", "Template Reset"),
        message: localizeTerm(
          this,
          "merchelloSettings_docTemplateResetSuccess",
          "Restored built-in template defaults.",
        ),
      },
    });
    await this._loadTemplates();
  }

  private async _deleteTemplate(template: DocumentTemplateDto): Promise<void> {
    if (!this._canWrite || template.isBuiltIn) return;
    const modal = this.#modalManager?.open(this, UMB_CONFIRM_MODAL, {
      data: {
        headline: localizeTerm(
          this,
          "merchelloSettings_deleteDocTemplateHeadline",
          "Delete Document Template",
        ),
        content: localizeTerm(
          this,
          "merchelloSettings_deleteDocTemplateContent",
          'Delete custom document template "%0%"?',
          template.name,
        ),
        confirmLabel: localizeTerm(this, "merchelloCommon_delete", "Delete"),
        color: "danger",
      },
    });
    try {
      await modal?.onSubmit();
    } catch {
      return;
    }

    const { error } = await MerchelloApi.deleteDocumentTemplate(template.id);
    if (!this.#isConnected) return;
    if (error) {
      this.#notificationContext?.peek("danger", {
        data: { headline: localizeTerm(this, "merchelloStatus_error", "Error"), message: error.message },
      });
      return;
    }

    await this._loadTemplates();
  }

  private _getFormatLabel(format: DocumentOutputFormat): string {
    switch (format) {
      case DocumentOutputFormat.Pdf:
        return "PDF";
      case DocumentOutputFormat.Html:
        return "HTML";
      case DocumentOutputFormat.Csv:
        return "CSV";
      case DocumentOutputFormat.Xml:
        return "XML";
      case DocumentOutputFormat.Json:
        return "JSON";
      default:
        return localizeTerm(this, "merchelloSettings_formatOther", "Other");
    }
  }

  private _getPaperSizeLabel(paperSize?: PdfPageSize): string | null {
    switch (paperSize) {
      case PdfPageSize.A4:
        return "A4";
      case PdfPageSize.Letter:
        return "Letter";
      case PdfPageSize.Legal:
        return "Legal";
      default:
        return null;
    }
  }

  override render() {
    return html`
      <uui-box
        headline=${localizeTerm(
          this,
          "merchelloSettings_docTemplatesHeadline",
          "Print & Export Templates",
        )}>
        <p class="intro">
          ${localizeTerm(
            this,
            "merchelloSettings_docTemplatesCustomizerIntro",
            "Customize built-in PDF invoices, packing slips, and pick lists (paper size, logo, bank details, columns, and custom HTML-to-PDF layouts), manage CSV/XML/JSON exports, or register custom Razor views under",
          )}
          <code>~/Views/Merchello/Print/</code>
          ${localizeTerm(this, "merchelloSettings_docTemplatesIntroOr", "or")}
          <code>~/Views/Merchello/Export/</code>.
        </p>

        <div class="precedence-callout" role="note">
          <uui-icon name="icon-info"></uui-icon>
          <span>
            <strong>${localizeTerm(
              this,
              "merchelloSettings_docTemplatesPrecedenceTitle",
              "Rendering precedence:",
            )}</strong>
            ${localizeTerm(
              this,
              "merchelloSettings_docTemplatesPrecedenceBody",
              "1. Custom Razor View path (highest) → 2. Custom HTML Content with {{tokens}} → 3. Built-in Native PDF Settings & Layout (paper size, logo, columns, bank details).",
            )}
          </span>
        </div>

        ${this._canWrite
          ? html`
              <div class="toolbar">
                <uui-button
                  look="primary"
                  label=${localizeTerm(
                    this,
                    "merchelloSettings_addCustomTemplate",
                    "Add Custom Template",
                  )}
                  @click=${() => void this._openCustomizerModal()}>
                  <uui-icon name="icon-add"></uui-icon>
                  ${localizeTerm(this, "merchelloSettings_addCustomTemplate", "Add Custom Template")}
                </uui-button>
              </div>
            `
          : nothing}

        ${this._isLoading
          ? html`<div class="loading"><uui-loader></uui-loader></div>`
          : this._errorMessage
            ? html`
                <div class="error-banner" role="alert">
                  <div class="error-banner-text">
                    <uui-icon name="icon-alert"></uui-icon>
                    <span>${this._errorMessage}</span>
                  </div>
                  <uui-button
                    compact
                    look="secondary"
                    label=${localizeTerm(this, "merchelloCommon_retry", "Retry")}
                    @click=${() => void this._loadTemplates()}>
                    ${localizeTerm(this, "merchelloCommon_retry", "Retry")}
                  </uui-button>
                </div>
              `
            : this._templates.length === 0
              ? html`
                  <div class="empty-state">
                    <p>
                      ${localizeTerm(
                        this,
                        "merchelloSettings_docTemplatesEmpty",
                        "No document templates are configured for this store yet.",
                      )}
                    </p>
                  </div>
                `
              : html`
              <div class="table-container">
                <uui-table>
                  <uui-table-head>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloSettings_colTemplate", "Template")}</uui-table-head-cell>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_alias", "Alias")}</uui-table-head-cell>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_category", "Category")}</uui-table-head-cell>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloSettings_colFormat", "Format")}</uui-table-head-cell>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_status", "Status")}</uui-table-head-cell>
                    <uui-table-head-cell class="actions-col">${localizeTerm(
                      this,
                      "merchelloCommon_actions",
                      "Actions",
                    )}</uui-table-head-cell>
                  </uui-table-head>
                  ${this._templates.map((tpl) => {
                    const paperSize =
                      tpl.templateType === DocumentTemplateType.Print &&
                      tpl.outputFormat === DocumentOutputFormat.Pdf
                        ? this._getPaperSizeLabel(tpl.pdfSettings?.paperSize)
                        : null;
                    const supportsPreview =
                      tpl.templateType === DocumentTemplateType.Print ||
                      (tpl.templateType === DocumentTemplateType.Export &&
                        tpl.outputFormat === DocumentOutputFormat.Csv);
                    return html`
                      <uui-table-row>
                        <uui-table-cell>
                          <div class="tpl-name">
                            <strong>${tpl.name}</strong>
                            ${tpl.isBuiltIn
                              ? html`<uui-tag look="secondary">${localizeTerm(
                                  this,
                                  "merchelloSettings_builtInTag",
                                  "Built-in",
                                )}</uui-tag>`
                              : nothing}
                            ${tpl.isCustomized
                              ? html`<uui-tag color="positive" look="outline">${localizeTerm(
                                  this,
                                  "merchelloSettings_customizedTag",
                                  "Customized",
                                )}</uui-tag>`
                              : nothing}
                            ${tpl.isDefault
                              ? html`<uui-tag color="positive" look="secondary">${localizeTerm(
                                  this,
                                  "merchelloCommon_default",
                                  "Default",
                                )}</uui-tag>`
                              : nothing}
                          </div>
                          ${tpl.description ? html`<div class="tpl-desc">${tpl.description}</div>` : nothing}
                        </uui-table-cell>
                        <uui-table-cell class="nowrap-col"><code>${tpl.alias}</code></uui-table-cell>
                        <uui-table-cell class="nowrap-col">
                          ${tpl.templateType === DocumentTemplateType.Print
                            ? localizeTerm(this, "merchelloSettings_categoryPrint", "Print")
                            : localizeTerm(this, "merchelloCommon_export", "Export")}
                        </uui-table-cell>
                        <uui-table-cell class="nowrap-col">
                          <span>${this._getFormatLabel(tpl.outputFormat)}</span>
                          ${paperSize ? html` <uui-tag look="outline">${paperSize}</uui-tag>` : nothing}
                        </uui-table-cell>
                        <uui-table-cell class="nowrap-col">
                          <span class="badge ${tpl.isEnabled ? "positive" : "default"}">
                            ${tpl.isEnabled
                              ? localizeTerm(this, "merchelloCommon_enabled", "Enabled")
                              : localizeTerm(this, "merchelloCommon_disabled", "Disabled")}
                          </span>
                        </uui-table-cell>
                        <uui-table-cell class="actions-col">
                          <div class="actions-cell">
                            ${supportsPreview
                              ? html`
                                  <uui-button
                                    compact
                                    look="secondary"
                                    label=${localizeTerm(
                                      this,
                                      "merchelloSettings_previewNamedTemplate",
                                      "Preview %0%",
                                      tpl.name,
                                    )}
                                    @click=${() => void this._openCustomizerModal(tpl, "preview")}>
                                    <uui-icon name="icon-eye"></uui-icon>
                                  </uui-button>
                                `
                              : nothing}
                            ${this._canWrite
                              ? html`
                                  <uui-button
                                    compact
                                    look="secondary"
                                    label=${tpl.isBuiltIn
                                      ? localizeTerm(
                                          this,
                                          "merchelloSettings_customizeBuiltInTitle",
                                          "Customise %0%",
                                          tpl.name,
                                        )
                                      : localizeTerm(
                                          this,
                                          "merchelloSettings_editReasonAria",
                                          "Edit %0%",
                                          tpl.name,
                                        )}
                                    @click=${() => void this._openCustomizerModal(tpl, "settings")}>
                                    <uui-icon name="icon-edit"></uui-icon>
                                  </uui-button>
                                  ${tpl.isBuiltIn && tpl.isCustomized
                                    ? html`
                                        <uui-button
                                          compact
                                          look="secondary"
                                          color="danger"
                                          label=${localizeTerm(
                                            this,
                                            "merchelloSettings_resetNamedTemplate",
                                            "Reset %0% to Default",
                                            tpl.name,
                                          )}
                                          @click=${() => void this._resetBuiltInTemplate(tpl)}>
                                          <uui-icon name="icon-undo"></uui-icon>
                                          ${localizeTerm(this, "merchelloSettings_resetToDefault", "Reset to Default")}
                                        </uui-button>
                                      `
                                    : !tpl.isBuiltIn
                                      ? html`
                                          <uui-button
                                            compact
                                            look="secondary"
                                            color="danger"
                                            label=${localizeTerm(
                                              this,
                                              "merchelloSettings_deleteReasonAria",
                                              "Delete %0%",
                                              tpl.name,
                                            )}
                                            @click=${() => void this._deleteTemplate(tpl)}>
                                            <uui-icon name="icon-trash"></uui-icon>
                                            ${localizeTerm(this, "merchelloCommon_delete", "Delete")}
                                          </uui-button>
                                        `
                                      : nothing}
                                `
                              : nothing}
                          </div>
                        </uui-table-cell>
                      </uui-table-row>
                    `;
                  })}
                </uui-table>
              </div>
            `}
      </uui-box>
    `;
  }

  static override readonly styles = [
    merchelloTableStyles,
    badgeStyles,
    css`
      :host {
        display: block;
        min-width: 0;
        max-width: 100%;
      }
      .intro {
        margin: 0 0 var(--uui-size-space-3) 0;
        color: var(--uui-color-text-alt);
        font-size: 0.875rem;
      }
      .precedence-callout {
        display: flex;
        align-items: center;
        gap: var(--uui-size-space-3);
        padding: var(--uui-size-space-3) var(--uui-size-space-4);
        margin-bottom: var(--uui-size-space-4);
        border: 1px solid var(--uui-color-border);
        border-radius: var(--uui-border-radius);
        background: var(--uui-color-surface-alt);
        color: var(--uui-color-text);
        font-size: var(--uui-type-small-size);
        line-height: 1.45;
      }
      .precedence-callout uui-icon {
        flex-shrink: 0;
        color: var(--uui-color-interactive);
      }
      .loading {
        display: flex;
        justify-content: center;
        padding: var(--uui-size-space-5);
      }
      .toolbar {
        margin-bottom: var(--uui-size-space-4);
      }
      .tpl-name {
        display: flex;
        align-items: center;
        gap: var(--uui-size-space-2);
        flex-wrap: wrap;
      }
      .tpl-desc {
        font-size: 0.8125rem;
        color: var(--uui-color-text-alt);
        margin-top: 2px;
      }
      .actions-cell {
        display: flex;
        align-items: center;
        justify-content: flex-end;
        gap: var(--uui-size-space-1);
        flex-wrap: wrap;
      }
      .error-banner {
        display: flex;
        align-items: center;
        justify-content: space-between;
        gap: var(--uui-size-space-3);
        padding: var(--uui-size-space-3) var(--uui-size-space-4);
        border: 1px solid var(--uui-color-danger);
        border-radius: var(--uui-border-radius);
        background: var(--uui-color-danger-surface, var(--uui-color-surface-alt));
        color: var(--uui-color-danger);
        font-size: var(--uui-type-small-size);
      }
      .error-banner-text {
        display: flex;
        align-items: center;
        gap: var(--uui-size-space-2);
      }
      .empty-state {
        padding: var(--uui-size-space-5);
        text-align: center;
        color: var(--uui-color-text-alt);
        border: 1px dashed var(--uui-color-border);
        border-radius: var(--uui-border-radius);
      }
      .empty-state p {
        margin: 0;
      }
    `,
  ];
}

declare global {
  interface HTMLElementTagNameMap {
    "merchello-document-templates-tab": MerchelloDocumentTemplatesTabElement;
  }
}
