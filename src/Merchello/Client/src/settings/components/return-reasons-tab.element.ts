import { LitElement, css, html, nothing, customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { UMB_CONFIRM_MODAL, UMB_MODAL_MANAGER_CONTEXT } from "@umbraco-cms/backoffice/modal";
import type { UmbModalManagerContext } from "@umbraco-cms/backoffice/modal";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import { MerchelloApi } from "@api/merchello-api.js";
import type { ReturnReasonDto } from "@returns/types/return.types.js";
import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import { MerchelloPermissionsController } from "@permissions/controllers/permissions.controller.js";
import { localizeTerm } from "@localization/utils/localize.js";

@customElement("merchello-return-reasons-tab")
export class MerchelloReturnReasonsTabElement extends UmbElementMixin(LitElement) {
  #permissions = new MerchelloPermissionsController(this);
  #modalManager?: UmbModalManagerContext;
  #notificationContext?: UmbNotificationContext;

  @state() private _reasons: ReturnReasonDto[] = [];
  @state() private _isLoading = true;
  @state() private _showForm = false;
  @state() private _editingId: string | null = null;
  @state() private _name = "";
  @state() private _description = "";
  @state() private _requiresCustomerComment = false;
  @state() private _isActive = true;
  @state() private _sortOrder = "0";
  @state() private _isSaving = false;

  constructor() {
    super();
    this.consumeContext(UMB_MODAL_MANAGER_CONTEXT, (ctx) => {
      this.#modalManager = ctx;
    });
    this.consumeContext(UMB_NOTIFICATION_CONTEXT, (ctx) => {
      this.#notificationContext = ctx;
    });
  }

  #handleStoreChanged = (): void => {
    this._showForm = false;
    this._editingId = null;
    void this._loadReasons();
  };

  override connectedCallback(): void {
    super.connectedCallback();
    window.addEventListener("merchello:store-changed", this.#handleStoreChanged);
    void this._loadReasons();
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    window.removeEventListener("merchello:store-changed", this.#handleStoreChanged);
  }

  private get _canWrite(): boolean {
    return this.#permissions.has(MERCHELLO_PERMISSIONS.settingsWrite);
  }

  private async _loadReasons(): Promise<void> {
    this._isLoading = true;
    const { data, error } = await MerchelloApi.getReturnReasons(false);
    if (error) {
      this.#notificationContext?.peek("danger", {
        data: { headline: localizeTerm(this, "merchelloStatus_error", "Error"), message: error.message },
      });
    } else if (data) {
      this._reasons = data;
    }
    this._isLoading = false;
  }

  private _openForm(reason?: ReturnReasonDto): void {
    this._editingId = reason?.id ?? null;
    this._name = reason?.name ?? "";
    this._description = reason?.description ?? "";
    this._requiresCustomerComment = reason?.requiresCustomerComment ?? false;
    this._isActive = reason?.isActive ?? true;
    this._sortOrder = String(reason?.sortOrder ?? (this._reasons.length + 1) * 10);
    this._showForm = true;
  }

  private async _saveReason(): Promise<void> {
    if (this._isSaving || !this._canWrite) return;
    if (!this._name.trim()) {
      this.#notificationContext?.peek("warning", {
        data: {
          headline: localizeTerm(this, "merchelloSettings_validationHeadline", "Validation"),
          message: localizeTerm(
            this,
            "merchelloSettings_returnReasonNameRequired",
            "Return reason name is required.",
          ),
        },
      });
      return;
    }

    this._isSaving = true;
    const payload = {
      name: this._name.trim(),
      description: this._description.trim() || null,
      requiresCustomerComment: this._requiresCustomerComment,
      isActive: this._isActive,
      sortOrder: Number.parseInt(this._sortOrder, 10) || 0,
    };

    const { error } = this._editingId
      ? await MerchelloApi.updateReturnReason(this._editingId, payload)
      : await MerchelloApi.createReturnReason(payload);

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
          ? localizeTerm(this, "merchelloSettings_returnReasonUpdated", "Return reason updated.")
          : localizeTerm(this, "merchelloSettings_returnReasonCreated", "Return reason created."),
      },
    });
    this._showForm = false;
    this._editingId = null;
    await this._loadReasons();
  }

  private async _deleteReason(reason: ReturnReasonDto): Promise<void> {
    if (!this._canWrite) return;
    const modal = this.#modalManager?.open(this, UMB_CONFIRM_MODAL, {
      data: {
        headline: localizeTerm(
          this,
          "merchelloSettings_deleteReturnReasonHeadline",
          "Delete Return Reason",
        ),
        content: localizeTerm(
          this,
          "merchelloSettings_deleteReturnReasonContent",
          'Delete "%0%"? Reasons already referenced by historical returns cannot be deleted — deactivate them instead.',
          reason.name,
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

    const { error } = await MerchelloApi.deleteReturnReason(reason.id);
    if (error) {
      this.#notificationContext?.peek("danger", {
        data: { headline: localizeTerm(this, "merchelloStatus_error", "Error"), message: error.message },
      });
      return;
    }

    await this._loadReasons();
  }

  override render() {
    return html`
      <uui-box
        headline=${localizeTerm(
          this,
          "merchelloSettings_returnReasonsHeadline",
          "Return Reasons",
        )}
      >
        <p class="intro">
          ${localizeTerm(
            this,
            "merchelloSettings_returnReasonsIntro",
            "Configure the return reasons customers and staff can choose when creating a Return Merchandise Authorization (RMA).",
          )}
        </p>

        ${this._canWrite
          ? html`
              <div class="toolbar">
                <uui-button
                  look="primary"
                  label=${localizeTerm(this, "merchelloSettings_addReturnReason", "Add Return Reason")}
                  @click=${() => this._openForm()}
                >
                  <uui-icon name="icon-add"></uui-icon>
                  ${localizeTerm(this, "merchelloSettings_addReturnReason", "Add Return Reason")}
                </uui-button>
              </div>
            `
          : nothing}

        ${this._showForm && this._canWrite
          ? html`
              <div class="editor-card">
                <h4>
                  ${this._editingId
                    ? localizeTerm(this, "merchelloSettings_editReturnReasonTitle", "Edit Return Reason")
                    : localizeTerm(this, "merchelloSettings_newReturnReasonTitle", "New Return Reason")}
                </h4>
                <div class="form-grid">
                  <uui-form-layout-item>
                    <uui-label slot="label" required>
                      ${localizeTerm(this, "merchelloCommon_name", "Name")}
                    </uui-label>
                    <uui-input
                      label=${localizeTerm(this, "merchelloCommon_name", "Name")}
                      .value=${this._name}
                      placeholder=${localizeTerm(this, "merchelloSettings_returnReasonNamePlaceholder", "e.g., Damaged in transit")}
                      @input=${(e: Event) => (this._name = (e.target as HTMLInputElement).value)}
                    ></uui-input>
                  </uui-form-layout-item>

                  <uui-form-layout-item>
                    <uui-label slot="label">
                      ${localizeTerm(this, "merchelloCommon_sortOrder", "Sort order")}
                    </uui-label>
                    <uui-input
                      type="number"
                      label=${localizeTerm(this, "merchelloCommon_sortOrder", "Sort order")}
                      .value=${this._sortOrder}
                      @input=${(e: Event) => (this._sortOrder = (e.target as HTMLInputElement).value)}
                    ></uui-input>
                  </uui-form-layout-item>

                  <uui-form-layout-item class="full-span">
                    <uui-label slot="label">
                      ${localizeTerm(this, "merchelloCommon_description", "Description")}
                    </uui-label>
                    <uui-input
                      label=${localizeTerm(this, "merchelloCommon_description", "Description")}
                      .value=${this._description}
                      @input=${(e: Event) => (this._description = (e.target as HTMLInputElement).value)}
                    ></uui-input>
                  </uui-form-layout-item>
                </div>

                <div class="editor-footer">
                  <div class="toggles">
                    <uui-toggle
                      label=${localizeTerm(this, "merchelloSettings_requiresCustomerCommentLabel", "Require customer comment")}
                      .checked=${this._requiresCustomerComment}
                      @change=${(e: Event) =>
                        (this._requiresCustomerComment = (e.target as HTMLInputElement).checked)}
                    ></uui-toggle>
                    <uui-toggle
                      label=${localizeTerm(this, "merchelloCommon_active", "Active")}
                      .checked=${this._isActive}
                      @change=${(e: Event) => (this._isActive = (e.target as HTMLInputElement).checked)}
                    ></uui-toggle>
                  </div>
                  <div class="editor-buttons">
                    <uui-button
                      look="secondary"
                      label=${localizeTerm(this, "merchelloCommon_cancel", "Cancel")}
                      @click=${() => (this._showForm = false)}
                    >
                      ${localizeTerm(this, "merchelloCommon_cancel", "Cancel")}
                    </uui-button>
                    <uui-button
                      look="primary"
                      color="positive"
                      label=${localizeTerm(this, "merchelloSettings_saveReturnReasonAria", "Save Return Reason")}
                      ?disabled=${this._isSaving}
                      @click=${() => void this._saveReason()}
                    >
                      ${this._editingId
                        ? localizeTerm(this, "merchelloCommon_update", "Update")
                        : localizeTerm(this, "merchelloCommon_create", "Create")}
                    </uui-button>
                  </div>
                </div>
              </div>
            `
          : nothing}

        ${this._isLoading
          ? html`<uui-loader></uui-loader>`
          : this._reasons.length === 0
            ? html`
                <p class="empty">
                  ${localizeTerm(this, "merchelloSettings_noReturnReasons", "No return reasons configured yet.")}
                </p>
              `
            : html`
                <uui-table>
                  <uui-table-head>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_name", "Name")}</uui-table-head-cell>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_description", "Description")}</uui-table-head-cell>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloSettings_colRequiresComment", "Comment Required")}</uui-table-head-cell>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_sortOrder", "Sort order")}</uui-table-head-cell>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_active", "Active")}</uui-table-head-cell>
                    ${this._canWrite
                      ? html`<uui-table-head-cell class="actions-col">${localizeTerm(
                          this,
                          "merchelloCommon_actions",
                          "Actions",
                        )}</uui-table-head-cell>`
                      : nothing}
                  </uui-table-head>
                  ${this._reasons.map(
                    (reason) => html`
                      <uui-table-row>
                        <uui-table-cell><strong>${reason.name}</strong></uui-table-cell>
                        <uui-table-cell>${reason.description || "—"}</uui-table-cell>
                        <uui-table-cell>
                          ${reason.requiresCustomerComment
                            ? localizeTerm(this, "merchelloCommon_yes", "Yes")
                            : localizeTerm(this, "merchelloCommon_no", "No")}
                        </uui-table-cell>
                        <uui-table-cell>${reason.sortOrder}</uui-table-cell>
                        <uui-table-cell>
                          ${reason.isActive
                            ? localizeTerm(this, "merchelloCommon_active", "Active")
                            : localizeTerm(this, "merchelloCommon_inactive", "Inactive")}
                        </uui-table-cell>
                        ${this._canWrite
                          ? html`
                              <uui-table-cell class="actions-col">
                                <uui-button
                                  compact
                                  look="secondary"
                                  label=${localizeTerm(this, "merchelloCommon_edit", "Edit")}
                                  @click=${() => this._openForm(reason)}
                                >
                                  <uui-icon name="icon-edit"></uui-icon>
                                </uui-button>
                                <uui-button
                                  compact
                                  look="secondary"
                                  color="danger"
                                  label=${localizeTerm(this, "merchelloCommon_delete", "Delete")}
                                  @click=${() => void this._deleteReason(reason)}
                                >
                                  <uui-icon name="icon-trash"></uui-icon>
                                </uui-button>
                              </uui-table-cell>
                            `
                          : nothing}
                      </uui-table-row>
                    `,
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
      grid-template-columns: repeat(auto-fit, minmax(210px, 1fr));
      gap: var(--uui-size-space-3);
    }

    .form-grid .full-span {
      grid-column: 1 / -1;
    }

    .editor-footer {
      display: flex;
      align-items: center;
      justify-content: space-between;
      margin-top: var(--uui-size-space-4);
      gap: var(--uui-size-space-3);
      flex-wrap: wrap;
    }

    .toggles {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-4);
      flex-wrap: wrap;
    }

    .editor-buttons {
      display: flex;
      gap: var(--uui-size-space-2);
    }

    .actions-col {
      width: 110px;
      text-align: end;
    }

    .empty {
      color: var(--uui-color-text-alt);
      font-style: italic;
    }
  `;
}

export default MerchelloReturnReasonsTabElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-return-reasons-tab": MerchelloReturnReasonsTabElement;
  }
}
