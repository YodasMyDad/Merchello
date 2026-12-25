import { html, css, nothing, customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbModalBaseElement } from "@umbraco-cms/backoffice/modal";
import { umbFocus } from "@umbraco-cms/backoffice/lit-element";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import { MerchelloApi } from "@api/merchello-api.js";
import { modalLayoutStyles } from "@shared/styles/modal-layout.styles.js";
import { localizeTerm } from "@localization/utils/localize.js";
import type { ReturnReasonModalData, ReturnReasonModalValue } from "@settings/modals/return-reason-modal.token.js";

@customElement("merchello-return-reason-modal")
export class MerchelloReturnReasonModalElement extends UmbModalBaseElement<
  ReturnReasonModalData,
  ReturnReasonModalValue
> {
  #notificationContext?: UmbNotificationContext;

  @state() private _name = "";
  @state() private _description = "";
  @state() private _requiresCustomerComment = false;
  @state() private _isActive = true;
  @state() private _isSaving = false;
  @state() private _errorMessage: string | null = null;

  constructor() {
    super();
    this.consumeContext(UMB_NOTIFICATION_CONTEXT, (ctx) => {
      this.#notificationContext = ctx;
    });
  }

  override connectedCallback(): void {
    super.connectedCallback();
    const reason = this.data?.reason;
    if (reason) {
      this._name = reason.name;
      this._description = reason.description ?? "";
      this._requiresCustomerComment = reason.requiresCustomerComment;
      this._isActive = reason.isActive;
    }
  }

  private get _isEdit(): boolean {
    return Boolean(this.data?.reason);
  }

  private async _handleSubmit(e: Event): Promise<void> {
    e.preventDefault();
    if (this._isSaving) return;

    const trimmedName = this._name.trim();
    if (!trimmedName) {
      this._errorMessage = localizeTerm(
        this,
        "merchelloSettings_returnReasonNameRequired",
        "Return reason name is required.",
      );
      return;
    }

    this._isSaving = true;
    this._errorMessage = null;

    const payload = {
      name: trimmedName,
      description: this._description.trim() || null,
      requiresCustomerComment: this._requiresCustomerComment,
      isActive: this._isActive,
      sortOrder: this.data?.reason?.sortOrder ?? this.data?.nextSortOrder ?? 10,
    };

    const { error } = this.data?.reason
      ? await MerchelloApi.updateReturnReason(this.data.reason.id, payload)
      : await MerchelloApi.createReturnReason(payload);

    if (!this.isConnected) return;
    this._isSaving = false;

    if (error) {
      this._errorMessage = error.message;
      return;
    }

    this.#notificationContext?.peek("positive", {
      data: {
        headline: localizeTerm(this, "merchelloSettings_savedHeadline", "Saved"),
        message: this._isEdit
          ? localizeTerm(this, "merchelloSettings_returnReasonUpdated", "Return reason updated.")
          : localizeTerm(this, "merchelloSettings_returnReasonCreated", "Return reason created."),
      },
    });

    this.value = { isSaved: true };
    this.modalContext?.submit();
  }

  override render() {
    const headline = this._isEdit
      ? localizeTerm(this, "merchelloSettings_editReturnReasonTitle", "Edit Return Reason")
      : localizeTerm(this, "merchelloSettings_newReturnReasonTitle", "New Return Reason");

    return html`
      <umb-body-layout headline=${headline}>
        <div id="main">
          ${this._errorMessage
            ? html`
                <div class="error-banner" role="alert">
                  <uui-icon name="icon-alert"></uui-icon>
                  <span>${this._errorMessage}</span>
                </div>
              `
            : nothing}

          <uui-box>
            <uui-form>
              <form id="return-reason-form" @submit=${this._handleSubmit}>
                <uui-form-layout-item>
                  <uui-label slot="label" for="reason-name" required>
                    ${localizeTerm(this, "merchelloCommon_name", "Name")}
                  </uui-label>
                  <uui-input
                    ${umbFocus()}
                    id="reason-name"
                    label=${localizeTerm(this, "merchelloCommon_name", "Name")}
                    .value=${this._name}
                    placeholder=${localizeTerm(
                      this,
                      "merchelloSettings_returnReasonNamePlaceholder",
                      "e.g., Damaged in transit",
                    )}
                    maxlength="200"
                    required
                    @input=${(e: Event) => {
                      this._name = (e.target as HTMLInputElement).value;
                      this._errorMessage = null;
                    }}
                  ></uui-input>
                </uui-form-layout-item>

                <uui-form-layout-item>
                  <uui-label slot="label" for="reason-description">
                    ${localizeTerm(this, "merchelloCommon_description", "Description")}
                  </uui-label>
                  <uui-textarea
                    id="reason-description"
                    label=${localizeTerm(this, "merchelloCommon_description", "Description")}
                    rows="3"
                    maxlength="1000"
                    .value=${this._description}
                    placeholder=${localizeTerm(
                      this,
                      "merchelloSettings_optionalDescriptionPlaceholder",
                      "Optional description",
                    )}
                    @input=${(e: Event) => (this._description = (e.target as HTMLTextAreaElement).value)}
                  ></uui-textarea>
                </uui-form-layout-item>

                <uui-form-layout-item>
                  <uui-toggle
                    label=${localizeTerm(
                      this,
                      "merchelloSettings_requiresCustomerCommentLabel",
                      "Require customer comment",
                    )}
                    .checked=${this._requiresCustomerComment}
                    @change=${(e: Event) =>
                      (this._requiresCustomerComment = (e.target as HTMLInputElement).checked)}
                  ></uui-toggle>
                  <span slot="description">
                    ${localizeTerm(
                      this,
                      "merchelloSettings_requiresCustomerCommentHelp",
                      "Customers and staff must provide a comment explaining the issue when selecting this reason.",
                    )}
                  </span>
                </uui-form-layout-item>

                <uui-form-layout-item>
                  <uui-toggle
                    label=${localizeTerm(this, "merchelloCommon_active", "Active")}
                    .checked=${this._isActive}
                    @change=${(e: Event) => (this._isActive = (e.target as HTMLInputElement).checked)}
                  ></uui-toggle>
                  <span slot="description">
                    ${localizeTerm(
                      this,
                      "merchelloSettings_returnReasonActiveHelp",
                      "Inactive reasons are hidden from new return requests while preserving historical RMAs.",
                    )}
                  </span>
                </uui-form-layout-item>
              </form>
            </uui-form>
          </uui-box>
        </div>

        <div slot="actions">
          <uui-button
            look="secondary"
            label=${localizeTerm(this, "merchelloCommon_cancel", "Cancel")}
            @click=${() => this.modalContext?.reject()}
          >
            ${localizeTerm(this, "merchelloCommon_cancel", "Cancel")}
          </uui-button>
          <uui-button
            type="submit"
            form="return-reason-form"
            look="primary"
            color="positive"
            label=${localizeTerm(this, "merchelloSettings_saveReturnReasonAria", "Save Return Reason")}
            .state=${this._isSaving ? "waiting" : undefined}
            ?disabled=${this._isSaving}
          >
            ${this._isEdit
              ? localizeTerm(this, "merchelloCommon_update", "Update")
              : localizeTerm(this, "merchelloCommon_create", "Create")}
          </uui-button>
        </div>
      </umb-body-layout>
    `;
  }

  static override readonly styles = [
    modalLayoutStyles,
    css`
      :host {
        --merchello-modal-min-width: 100%;
      }

      .error-banner {
        display: flex;
        align-items: center;
        gap: var(--uui-size-space-2);
        padding: var(--uui-size-space-3) var(--uui-size-space-4);
        background: var(--uui-color-danger-standalone);
        color: var(--uui-color-danger-contrast);
        border-radius: var(--uui-border-radius);
        font-size: 0.875rem;
      }

      form {
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-2);
      }
    `,
  ];
}

export default MerchelloReturnReasonModalElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-return-reason-modal": MerchelloReturnReasonModalElement;
  }
}
