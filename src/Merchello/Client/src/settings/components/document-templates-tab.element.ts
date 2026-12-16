import { LitElement, css, html, nothing, customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { UMB_CONFIRM_MODAL, UMB_MODAL_MANAGER_CONTEXT } from "@umbraco-cms/backoffice/modal";
import type { UmbModalManagerContext } from "@umbraco-cms/backoffice/modal";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import { MerchelloApi } from "@api/merchello-api.js";
import {
  DocumentEntityType,
  DocumentOutputFormat,
  DocumentTemplateType,
  type DocumentTemplateDto,
} from "@orders/types/order.types.js";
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

  @state() private _templates: DocumentTemplateDto[] = [];
  @state() private _isLoading = true;
  @state() private _showForm = false;
  @state() private _editingId: string | null = null;
  @state() private _alias = "";
  @state() private _name = "";
  @state() private _description = "";
  @state() private _templateType: DocumentTemplateType = DocumentTemplateType.Print;
  @state() private _entityType: DocumentEntityType = DocumentEntityType.Order;
  @state() private _outputFormat: DocumentOutputFormat = DocumentOutputFormat.Pdf;
  @state() private _viewPath = "";
  @state() private _templateContent: string | null = null;
  @state() private _isDefault = false;
  @state() private _isEnabled = true;
  @state() private _sortOrder = "50";
  @state() private _isSaving = false;

  #onStoreChanged = (): void => {
    this._showForm = false;
    this._editingId = null;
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
    window.addEventListener(MERCHELLO_STORE_CHANGED_EVENT, this.#onStoreChanged);
    void this._loadTemplates();
  }

  override disconnectedCallback(): void {
    window.removeEventListener(MERCHELLO_STORE_CHANGED_EVENT, this.#onStoreChanged);
    super.disconnectedCallback();
  }

  private get _canWrite(): boolean {
    return this.#permissions.has(MERCHELLO_PERMISSIONS.settingsWrite);
  }

  private async _loadTemplates(): Promise<void> {
    this._isLoading = true;
    const { data, error } = await MerchelloApi.getDocumentTemplates();
    if (error) {
      this.#notificationContext?.peek("danger", {
        data: { headline: localizeTerm(this, "merchelloStatus_error", "Error"), message: error.message },
      });
    } else if (data) {
      this._templates = data;
    }
    this._isLoading = false;
  }

  private _openForm(template?: DocumentTemplateDto): void {
    this._editingId = template && !template.isBuiltIn ? template.id : null;
    this._alias = template?.alias ?? "";
    this._name = template?.name ?? "";
    this._description = template?.description ?? "";
    this._templateType = template?.templateType ?? DocumentTemplateType.Print;
    this._entityType = template?.entityType ?? DocumentEntityType.Order;
    this._outputFormat = template?.outputFormat ?? DocumentOutputFormat.Pdf;
    this._viewPath = template?.viewPath ?? "";
    this._templateContent = template?.templateContent ?? null;
    this._isDefault = template?.isDefault ?? false;
    this._isEnabled = template?.isEnabled ?? true;
    this._sortOrder = String(template?.sortOrder ?? 50);
    this._showForm = true;
  }

  private async _saveTemplate(): Promise<void> {
    if (this._isSaving || !this._canWrite) return;
    if (!this._alias.trim() || !this._name.trim()) {
      this.#notificationContext?.peek("warning", {
        data: {
          headline: localizeTerm(this, "merchelloSettings_validationHeadline", "Validation"),
          message: localizeTerm(
            this,
            "merchelloSettings_aliasAndNameRequired",
            "Both Alias and Name are required.",
          ),
        },
      });
      return;
    }

    this._isSaving = true;
    const payload = {
      alias: this._alias.trim().toLowerCase(),
      name: this._name.trim(),
      description: this._description.trim() || null,
      templateType: this._templateType,
      entityType: this._entityType,
      outputFormat: this._outputFormat,
      viewPath: this._viewPath.trim() || null,
      templateContent: this._templateContent,
      isDefault: this._isDefault,
      isEnabled: this._isEnabled,
      sortOrder: Number.parseInt(this._sortOrder, 10) || 0,
    };

    const { error } = this._editingId
      ? await MerchelloApi.updateDocumentTemplate(this._editingId, payload)
      : await MerchelloApi.createDocumentTemplate(payload);

    this._isSaving = false;

    if (error) {
      this.#notificationContext?.peek("danger", {
        data: { headline: localizeTerm(this, "merchelloStatus_error", "Error"), message: error.message },
      });
      return;
    }

    this.#notificationContext?.peek("positive", {
      data: {
        headline: localizeTerm(this, "merchelloSettings_savedHeadline", "Saved"),
        message: this._editingId
          ? localizeTerm(this, "merchelloSettings_docTemplateUpdated", "Document template updated.")
          : localizeTerm(this, "merchelloSettings_docTemplateCreated", "Document template created."),
      },
    });
    this._showForm = false;
    this._editingId = null;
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
        return localizeTerm(this, "merchelloSettings_formatHtmlRazor", "HTML (Razor)");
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

  override render() {
    const typeOptions = [
      {
        name: localizeTerm(this, "merchelloSettings_templateTypePrintDocument", "Print Document"),
        value: String(DocumentTemplateType.Print),
        selected: this._templateType === DocumentTemplateType.Print,
      },
      {
        name: localizeTerm(this, "merchelloSettings_templateTypeDataExport", "Data Export"),
        value: String(DocumentTemplateType.Export),
        selected: this._templateType === DocumentTemplateType.Export,
      },
    ];
    const formatOptions = [
      { name: "PDF", value: String(DocumentOutputFormat.Pdf), selected: this._outputFormat === DocumentOutputFormat.Pdf },
      {
        name: localizeTerm(this, "merchelloSettings_formatHtmlRazorView", "HTML (Razor View)"),
        value: String(DocumentOutputFormat.Html),
        selected: this._outputFormat === DocumentOutputFormat.Html,
      },
      { name: "CSV", value: String(DocumentOutputFormat.Csv), selected: this._outputFormat === DocumentOutputFormat.Csv },
      { name: "XML", value: String(DocumentOutputFormat.Xml), selected: this._outputFormat === DocumentOutputFormat.Xml },
      { name: "JSON", value: String(DocumentOutputFormat.Json), selected: this._outputFormat === DocumentOutputFormat.Json },
    ];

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
            "merchelloSettings_docTemplatesIntroPrefix",
            "Manage built-in PDF invoices, packing slips, warehouse pick lists, and order exports (CSV, XML, JSON), or register custom Razor templates under",
          )}
          <code>~/Views/Merchello/Print/</code>
          ${localizeTerm(this, "merchelloSettings_docTemplatesIntroOr", "or")}
          <code>~/Views/Merchello/Export/</code>.
        </p>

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
                  @click=${() => this._openForm()}>
                  <uui-icon name="icon-add"></uui-icon>
                  ${localizeTerm(this, "merchelloSettings_addCustomTemplate", "Add Custom Template")}
                </uui-button>
              </div>
            `
          : nothing}

        ${this._showForm && this._canWrite
          ? html`
              <div class="editor-card">
                <h4>
                  ${this._editingId
                    ? localizeTerm(
                        this,
                        "merchelloSettings_editDocTemplateTitle",
                        "Edit Document Template",
                      )
                    : localizeTerm(
                        this,
                        "merchelloSettings_newDocTemplateTitle",
                        "New Custom Document Template",
                      )}
                </h4>
                <div class="form-grid">
                  <uui-form-layout-item>
                    <uui-label slot="label" required>
                      ${localizeTerm(this, "merchelloCommon_name", "Name")}
                    </uui-label>
                    <uui-input
                      label=${localizeTerm(this, "merchelloSettings_templateNameAria", "Template name")}
                      .value=${this._name}
                      placeholder=${localizeTerm(
                        this,
                        "merchelloSettings_templateNamePlaceholder",
                        "ERP XML Export",
                      )}
                      @input=${(e: Event) => (this._name = (e.target as HTMLInputElement).value)}
                    ></uui-input>
                  </uui-form-layout-item>
                  <uui-form-layout-item>
                    <uui-label slot="label" required>
                      ${localizeTerm(this, "merchelloCommon_alias", "Alias")}
                    </uui-label>
                    <uui-input
                      label=${localizeTerm(this, "merchelloSettings_templateAliasAria", "Template alias")}
                      .value=${this._alias}
                      placeholder="erp-orders-xml"
                      @input=${(e: Event) => (this._alias = (e.target as HTMLInputElement).value)}
                    ></uui-input>
                  </uui-form-layout-item>
                  <uui-form-layout-item>
                    <uui-label slot="label">
                      ${localizeTerm(this, "merchelloSettings_templateTypeLabel", "Template Type")}
                    </uui-label>
                    <uui-select
                      label=${localizeTerm(this, "merchelloSettings_templateTypeLabel", "Template Type")}
                      .options=${typeOptions}
                      @change=${(e: Event) =>
                        (this._templateType = Number((e.target as HTMLSelectElement).value) as DocumentTemplateType)}
                    ></uui-select>
                  </uui-form-layout-item>
                  <uui-form-layout-item>
                    <uui-label slot="label">
                      ${localizeTerm(this, "merchelloSettings_outputFormatLabel", "Output Format")}
                    </uui-label>
                    <uui-select
                      label=${localizeTerm(this, "merchelloSettings_outputFormatLabel", "Output Format")}
                      .options=${formatOptions}
                      @change=${(e: Event) =>
                        (this._outputFormat = Number((e.target as HTMLSelectElement).value) as DocumentOutputFormat)}
                    ></uui-select>
                  </uui-form-layout-item>
                  <uui-form-layout-item>
                    <uui-label slot="label">
                      ${localizeTerm(
                        this,
                        "merchelloSettings_optionalRazorViewPathLabel",
                        "Optional Razor View Path",
                      )}
                    </uui-label>
                    <uui-input
                      label=${localizeTerm(
                        this,
                        "merchelloSettings_razorViewPathAria",
                        "Razor view path",
                      )}
                      .value=${this._viewPath}
                      placeholder="~/Views/Merchello/Export/ErpOrders.cshtml"
                      @input=${(e: Event) => (this._viewPath = (e.target as HTMLInputElement).value)}
                    ></uui-input>
                  </uui-form-layout-item>
                  <uui-form-layout-item>
                    <uui-label slot="label">
                      ${localizeTerm(this, "merchelloCommon_description", "Description")}
                    </uui-label>
                    <uui-input
                      label=${localizeTerm(
                        this,
                        "merchelloSettings_templateDescriptionAria",
                        "Template description",
                      )}
                      .value=${this._description}
                      placeholder=${localizeTerm(
                        this,
                        "merchelloSettings_optionalDescriptionPlaceholder",
                        "Optional description",
                      )}
                      @input=${(e: Event) => (this._description = (e.target as HTMLInputElement).value)}
                    ></uui-input>
                  </uui-form-layout-item>
                </div>
                <div class="editor-footer">
                  <div class="toggles">
                    <uui-toggle
                      label=${localizeTerm(this, "merchelloCommon_enabled", "Enabled")}
                      .checked=${this._isEnabled}
                      @change=${(e: Event) => (this._isEnabled = (e.target as HTMLInputElement).checked)}
                    ></uui-toggle>
                    <uui-toggle
                      label=${localizeTerm(this, "merchelloCommon_default", "Default")}
                      .checked=${this._isDefault}
                      @change=${(e: Event) => (this._isDefault = (e.target as HTMLInputElement).checked)}
                    ></uui-toggle>
                  </div>
                  <div class="editor-buttons">
                    <uui-button
                      look="secondary"
                      label=${localizeTerm(this, "merchelloCommon_cancel", "Cancel")}
                      @click=${() => (this._showForm = false)}>
                      ${localizeTerm(this, "merchelloCommon_cancel", "Cancel")}
                    </uui-button>
                    <uui-button
                      look="primary"
                      color="positive"
                      label=${localizeTerm(this, "merchelloSettings_saveTemplateAria", "Save Template")}
                      ?disabled=${this._isSaving}
                      @click=${this._saveTemplate}
                    >
                      ${this._editingId
                        ? localizeTerm(this, "merchelloSettings_updateTemplateButton", "Update Template")
                        : localizeTerm(this, "merchelloSettings_createTemplateButton", "Create Template")}
                    </uui-button>
                  </div>
                </div>
              </div>
            `
          : nothing}

        ${this._isLoading
          ? html`<div class="loading"><uui-loader></uui-loader></div>`
          : html`
              <div class="table-container">
                <uui-table>
                  <uui-table-head>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloSettings_colTemplate", "Template")}</uui-table-head-cell>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_alias", "Alias")}</uui-table-head-cell>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_category", "Category")}</uui-table-head-cell>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloSettings_colFormat", "Format")}</uui-table-head-cell>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_status", "Status")}</uui-table-head-cell>
                    ${this._canWrite
                      ? html`<uui-table-head-cell class="actions-col">${localizeTerm(
                          this,
                          "merchelloCommon_actions",
                          "Actions",
                        )}</uui-table-head-cell>`
                      : nothing}
                  </uui-table-head>
                  ${this._templates.map(
                    (tpl) => html`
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
                        <uui-table-cell class="nowrap-col">${this._getFormatLabel(tpl.outputFormat)}</uui-table-cell>
                        <uui-table-cell class="nowrap-col">
                          <span class="badge ${tpl.isEnabled ? "positive" : "default"}">
                            ${tpl.isEnabled
                              ? localizeTerm(this, "merchelloCommon_enabled", "Enabled")
                              : localizeTerm(this, "merchelloCommon_disabled", "Disabled")}
                          </span>
                        </uui-table-cell>
                        ${this._canWrite
                          ? html`
                              <uui-table-cell class="actions-col">
                                <div class="actions-cell">
                                  ${!tpl.isBuiltIn
                                    ? html`
                                        <uui-button
                                          compact
                                          look="secondary"
                                          label=${localizeTerm(this, "merchelloCommon_edit", "Edit")}
                                          @click=${() => this._openForm(tpl)}>
                                          <uui-icon name="icon-edit"></uui-icon>
                                        </uui-button>
                                        <uui-button
                                          compact
                                          look="secondary"
                                          color="danger"
                                          label=${localizeTerm(this, "merchelloCommon_delete", "Delete")}
                                          @click=${() => this._deleteTemplate(tpl)}>
                                          <uui-icon name="icon-trash"></uui-icon>
                                        </uui-button>
                                      `
                                    : html`<span class="muted">${localizeTerm(
                                        this,
                                        "merchelloSettings_systemLabel",
                                        "System",
                                      )}</span>`}
                                </div>
                              </uui-table-cell>
                            `
                          : nothing}
                      </uui-table-row>
                    `
                  )}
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
      margin: 0 0 var(--uui-size-space-4) 0;
      color: var(--uui-color-text-alt);
      font-size: 0.875rem;
    }
    .loading {
      display: flex;
      justify-content: center;
      padding: var(--uui-size-space-5);
    }
    .toolbar {
      margin-bottom: var(--uui-size-space-4);
    }
    .editor-card {
      background: var(--uui-color-surface-alt);
      border: 1px solid var(--uui-color-border);
      border-radius: var(--uui-border-radius);
      padding: var(--uui-size-space-4);
      margin-bottom: var(--uui-size-space-4);
    }
    .editor-card h4 {
      margin: 0 0 var(--uui-size-space-3) 0;
    }
    .form-grid {
      display: grid;
      grid-template-columns: repeat(auto-fit, minmax(220px, 1fr));
      gap: var(--uui-size-space-3);
    }
    .form-grid uui-input,
    .form-grid uui-select {
      width: 100%;
    }
    .editor-footer {
      display: flex;
      align-items: center;
      justify-content: space-between;
      margin-top: var(--uui-size-space-4);
      gap: var(--uui-size-space-3);
      flex-wrap: wrap;
    }
    .toggles,
    .editor-buttons {
      display: flex;
      gap: var(--uui-size-space-3);
      align-items: center;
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
    .muted {
      color: var(--uui-color-text-alt);
      font-size: 0.8125rem;
    }
  `,
  ];
}

declare global {
  interface HTMLElementTagNameMap {
    "merchello-document-templates-tab": MerchelloDocumentTemplatesTabElement;
  }
}
