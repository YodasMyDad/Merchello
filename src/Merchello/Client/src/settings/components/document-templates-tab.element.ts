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

const FORMAT_LABELS: Record<DocumentOutputFormat, string> = {
  [DocumentOutputFormat.Pdf]: "PDF",
  [DocumentOutputFormat.Html]: "HTML (Razor)",
  [DocumentOutputFormat.Csv]: "CSV",
  [DocumentOutputFormat.Xml]: "XML",
  [DocumentOutputFormat.Json]: "JSON",
};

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
        data: { headline: "Error", message: error.message },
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
        data: { headline: "Validation", message: "Both Alias and Name are required." },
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
        data: { headline: "Error", message: error.message },
      });
      return;
    }

    this.#notificationContext?.peek("positive", {
      data: {
        headline: "Saved",
        message: this._editingId ? "Document template updated." : "Document template created.",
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
        headline: "Delete Document Template",
        content: `Delete custom document template "${template.name}"?`,
        confirmLabel: "Delete",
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
        data: { headline: "Error", message: error.message },
      });
      return;
    }

    await this._loadTemplates();
  }

  override render() {
    const typeOptions = [
      { name: "Print Document", value: String(DocumentTemplateType.Print), selected: this._templateType === DocumentTemplateType.Print },
      { name: "Data Export", value: String(DocumentTemplateType.Export), selected: this._templateType === DocumentTemplateType.Export },
    ];
    const formatOptions = [
      { name: "PDF", value: String(DocumentOutputFormat.Pdf), selected: this._outputFormat === DocumentOutputFormat.Pdf },
      { name: "HTML (Razor View)", value: String(DocumentOutputFormat.Html), selected: this._outputFormat === DocumentOutputFormat.Html },
      { name: "CSV", value: String(DocumentOutputFormat.Csv), selected: this._outputFormat === DocumentOutputFormat.Csv },
      { name: "XML", value: String(DocumentOutputFormat.Xml), selected: this._outputFormat === DocumentOutputFormat.Xml },
      { name: "JSON", value: String(DocumentOutputFormat.Json), selected: this._outputFormat === DocumentOutputFormat.Json },
    ];

    return html`
      <uui-box headline="Print &amp; Export Templates">
        <p class="intro">
          Manage built-in PDF invoices, packing slips, warehouse pick lists, and order exports (CSV, XML, JSON),
          or register custom Razor templates under <code>~/Views/Merchello/Print/</code> or <code>~/Views/Merchello/Export/</code>.
        </p>

        ${this._canWrite
          ? html`
              <div class="toolbar">
                <uui-button look="primary" label="Add Custom Template" @click=${() => this._openForm()}>
                  <uui-icon name="icon-add"></uui-icon>
                  Add Custom Template
                </uui-button>
              </div>
            `
          : nothing}

        ${this._showForm && this._canWrite
          ? html`
              <div class="editor-card">
                <h4>${this._editingId ? "Edit Document Template" : "New Custom Document Template"}</h4>
                <div class="form-grid">
                  <uui-form-layout-item>
                    <uui-label slot="label" required>Name</uui-label>
                    <uui-input
                      label="Template name"
                      .value=${this._name}
                      placeholder="ERP XML Export"
                      @input=${(e: Event) => (this._name = (e.target as HTMLInputElement).value)}
                    ></uui-input>
                  </uui-form-layout-item>
                  <uui-form-layout-item>
                    <uui-label slot="label" required>Alias</uui-label>
                    <uui-input
                      label="Template alias"
                      .value=${this._alias}
                      placeholder="erp-orders-xml"
                      @input=${(e: Event) => (this._alias = (e.target as HTMLInputElement).value)}
                    ></uui-input>
                  </uui-form-layout-item>
                  <uui-form-layout-item>
                    <uui-label slot="label">Template Type</uui-label>
                    <uui-select
                      label="Template type"
                      .options=${typeOptions}
                      @change=${(e: Event) =>
                        (this._templateType = Number((e.target as HTMLSelectElement).value) as DocumentTemplateType)}
                    ></uui-select>
                  </uui-form-layout-item>
                  <uui-form-layout-item>
                    <uui-label slot="label">Output Format</uui-label>
                    <uui-select
                      label="Output format"
                      .options=${formatOptions}
                      @change=${(e: Event) =>
                        (this._outputFormat = Number((e.target as HTMLSelectElement).value) as DocumentOutputFormat)}
                    ></uui-select>
                  </uui-form-layout-item>
                  <uui-form-layout-item>
                    <uui-label slot="label">Optional Razor View Path</uui-label>
                    <uui-input
                      label="Razor view path"
                      .value=${this._viewPath}
                      placeholder="~/Views/Merchello/Export/ErpOrders.cshtml"
                      @input=${(e: Event) => (this._viewPath = (e.target as HTMLInputElement).value)}
                    ></uui-input>
                  </uui-form-layout-item>
                  <uui-form-layout-item>
                    <uui-label slot="label">Description</uui-label>
                    <uui-input
                      label="Template description"
                      .value=${this._description}
                      placeholder="Optional description"
                      @input=${(e: Event) => (this._description = (e.target as HTMLInputElement).value)}
                    ></uui-input>
                  </uui-form-layout-item>
                </div>
                <div class="editor-footer">
                  <div class="toggles">
                    <uui-toggle
                      label="Enabled"
                      .checked=${this._isEnabled}
                      @change=${(e: Event) => (this._isEnabled = (e.target as HTMLInputElement).checked)}
                    ></uui-toggle>
                    <uui-toggle
                      label="Default"
                      .checked=${this._isDefault}
                      @change=${(e: Event) => (this._isDefault = (e.target as HTMLInputElement).checked)}
                    ></uui-toggle>
                  </div>
                  <div class="editor-buttons">
                    <uui-button look="secondary" label="Cancel" @click=${() => (this._showForm = false)}>
                      Cancel
                    </uui-button>
                    <uui-button
                      look="primary"
                      color="positive"
                      label="Save Template"
                      ?disabled=${this._isSaving}
                      @click=${this._saveTemplate}
                    >
                      ${this._editingId ? "Update Template" : "Create Template"}
                    </uui-button>
                  </div>
                </div>
              </div>
            `
          : nothing}

        ${this._isLoading
          ? html`<uui-loader></uui-loader>`
          : html`
              <uui-table>
                <uui-table-head>
                  <uui-table-head-cell>Template</uui-table-head-cell>
                  <uui-table-head-cell>Alias</uui-table-head-cell>
                  <uui-table-head-cell>Category</uui-table-head-cell>
                  <uui-table-head-cell>Format</uui-table-head-cell>
                  <uui-table-head-cell>Status</uui-table-head-cell>
                  ${this._canWrite ? html`<uui-table-head-cell class="actions-col">Actions</uui-table-head-cell>` : nothing}
                </uui-table-head>
                ${this._templates.map(
                  (tpl) => html`
                    <uui-table-row>
                      <uui-table-cell>
                        <div class="tpl-name">
                          <strong>${tpl.name}</strong>
                          ${tpl.isBuiltIn ? html`<uui-tag look="secondary">Built-in</uui-tag>` : nothing}
                          ${tpl.isDefault ? html`<uui-tag color="positive" look="secondary">Default</uui-tag>` : nothing}
                        </div>
                        ${tpl.description ? html`<div class="tpl-desc">${tpl.description}</div>` : nothing}
                      </uui-table-cell>
                      <uui-table-cell><code>${tpl.alias}</code></uui-table-cell>
                      <uui-table-cell>${tpl.templateType === DocumentTemplateType.Print ? "Print" : "Export"}</uui-table-cell>
                      <uui-table-cell>${FORMAT_LABELS[tpl.outputFormat] ?? "Other"}</uui-table-cell>
                      <uui-table-cell>${tpl.isEnabled ? "Enabled" : "Disabled"}</uui-table-cell>
                      ${this._canWrite
                        ? html`
                            <uui-table-cell class="actions-col">
                              ${!tpl.isBuiltIn
                                ? html`
                                    <uui-button compact look="secondary" label="Edit" @click=${() => this._openForm(tpl)}>
                                      <uui-icon name="icon-edit"></uui-icon>
                                    </uui-button>
                                    <uui-button compact look="secondary" color="danger" label="Delete" @click=${() => this._deleteTemplate(tpl)}>
                                      <uui-icon name="icon-trash"></uui-icon>
                                    </uui-button>
                                  `
                                : html`<span class="muted">System</span>`}
                            </uui-table-cell>
                          `
                        : nothing}
                    </uui-table-row>
                  `
                )}
              </uui-table>
            `}
      </uui-box>
    `;
  }

  static override readonly styles = css`
    :host {
      display: block;
    }
    .intro {
      margin: 0 0 var(--uui-size-space-4) 0;
      color: var(--uui-color-text-alt);
      font-size: 0.875rem;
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
    .actions-col {
      width: 110px;
      text-align: right;
    }
    .muted {
      color: var(--uui-color-text-alt);
      font-size: 0.8125rem;
    }
  `;
}

declare global {
  interface HTMLElementTagNameMap {
    "merchello-document-templates-tab": MerchelloDocumentTemplatesTabElement;
  }
}
