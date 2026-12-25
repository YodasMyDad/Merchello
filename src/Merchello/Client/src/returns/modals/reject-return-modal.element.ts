import { html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbModalBaseElement } from "@umbraco-cms/backoffice/modal";
import { umbFocus } from "@umbraco-cms/backoffice/lit-element";
import { MerchelloApi } from "@api/merchello-api.js";
import { modalLayoutStyles } from "@shared/styles/modal-layout.styles.js";
import { localizeTerm } from "@localization/utils/localize.js";
import type {
  RejectReturnModalData,
  RejectReturnModalValue,
} from "@returns/modals/reject-return-modal.token.js";

@customElement("merchello-reject-return-modal")
export class MerchelloRejectReturnModalElement extends UmbModalBaseElement<
  RejectReturnModalData,
  RejectReturnModalValue
> {
  @state() private _rejectionReason = "";
  @state() private _staffNotes = "";
  @state() private _isSaving = false;
  @state() private _errorMessage: string | null = null;

  override connectedCallback(): void {
    super.connectedCallback();
    this._staffNotes = this.data?.returnData?.staffNotes ?? "";
  }

  private async _handleSubmit(e: Event): Promise<void> {
    e.preventDefault();
    const ret = this.data?.returnData;
    if (this._isSaving || !ret) return;

    if (!this._rejectionReason.trim()) {
      this._errorMessage = localizeTerm(
        this,
        "merchelloReturns_rejectionReasonRequiredError",
        "Please provide a reason for rejecting this return.",
      );
      return;
    }

    this._isSaving = true;
    this._errorMessage = null;

    const { data, error } = await MerchelloApi.rejectReturn(ret.id, {
      rejectionReason: this._rejectionReason.trim(),
      staffNotes: this._staffNotes.trim() || null,
    });

    if (!this.isConnected) return;
    this._isSaving = false;

    if (error || !data) {
      this._errorMessage =
        error?.message ||
        localizeTerm(this, "merchelloReturns_failedToRejectReturn", "Failed to reject return.");
      return;
    }

    this.value = { rejected: true, returnData: data };
    this.modalContext?.submit();
  }

  private _handleCancel(): void {
    this.modalContext?.reject();
  }

  override render() {
    const ret = this.data?.returnData;
    const headline = ret
      ? localizeTerm(this, "merchelloReturns_rejectReturnHeadline", "Reject Return %0%", ret.rmaNumber)
      : localizeTerm(this, "merchelloReturns_rejectReturnTitle", "Reject Return");

    return html`
      <umb-body-layout headline=${headline}>
        <div id="main">
          ${this._errorMessage
            ? html`<div class="error-banner" role="alert"><uui-icon name="icon-alert"></uui-icon><span>${this._errorMessage}</span></div>`
            : nothing}

          <uui-box>
            <uui-form>
              <form id="reject-return-form" @submit=${this._handleSubmit}>
                <uui-form-layout-item>
                  <uui-label slot="label" for="reject-reason" required>
                    ${localizeTerm(this, "merchelloReturns_rejectionReasonLabel", "Rejection Reason (Visible to Customer)")}
                  </uui-label>
                  <uui-textarea
                    ${umbFocus()}
                    id="reject-reason"
                    rows="3"
                    required
                    label=${localizeTerm(this, "merchelloReturns_rejectionReasonLabel", "Rejection Reason (Visible to Customer)")}
                    placeholder=${localizeTerm(
                      this,
                      "merchelloReturns_rejectionReasonPlaceholder",
                      "Explain why this return cannot be approved...",
                    )}
                    .value=${this._rejectionReason}
                    @input=${(e: Event) => {
                      this._rejectionReason = (e.target as HTMLTextAreaElement).value;
                      this._errorMessage = null;
                    }}
                  ></uui-textarea>
                </uui-form-layout-item>

                <uui-form-layout-item>
                  <uui-label slot="label" for="reject-notes">
                    ${localizeTerm(this, "merchelloReturns_staffNotesLabel", "Staff Notes (Internal)")}
                  </uui-label>
                  <uui-textarea
                    id="reject-notes"
                    rows="3"
                    label=${localizeTerm(this, "merchelloReturns_staffNotesLabel", "Staff Notes (Internal)")}
                    .value=${this._staffNotes}
                    @input=${(e: Event) => (this._staffNotes = (e.target as HTMLTextAreaElement).value)}
                  ></uui-textarea>
                </uui-form-layout-item>
              </form>
            </uui-form>
          </uui-box>
        </div>

        <div slot="actions">
          <uui-button
            look="secondary"
            label=${localizeTerm(this, "merchelloCommon_cancel", "Cancel")}
            @click=${this._handleCancel}
          >
            ${localizeTerm(this, "merchelloCommon_cancel", "Cancel")}
          </uui-button>
          <uui-button
            type="submit"
            form="reject-return-form"
            look="primary"
            color="danger"
            label=${localizeTerm(this, "merchelloReturns_rejectReturnButton", "Reject Return")}
            .state=${this._isSaving ? "waiting" : undefined}
            ?disabled=${this._isSaving || !this._rejectionReason.trim()}
          >
            ${this._isSaving
              ? localizeTerm(this, "merchelloCommon_saving", "Saving...")
              : localizeTerm(this, "merchelloReturns_rejectReturnButton", "Reject Return")}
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

      form {
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-2);
      }

      .error-banner {
        display: flex;
        align-items: center;
        gap: var(--uui-size-space-2);
        padding: var(--uui-size-space-3) var(--uui-size-space-4);
        border-radius: var(--uui-border-radius);
        background: var(--uui-color-danger-standalone);
        color: var(--uui-color-danger-contrast);
        font-size: 0.875rem;
      }
    `,
  ];
}

export default MerchelloRejectReturnModalElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-reject-return-modal": MerchelloRejectReturnModalElement;
  }
}
