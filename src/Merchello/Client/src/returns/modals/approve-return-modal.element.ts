import { html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbModalBaseElement } from "@umbraco-cms/backoffice/modal";
import { MerchelloApi } from "@api/merchello-api.js";
import { modalLayoutStyles } from "@shared/styles/modal-layout.styles.js";
import { localizeTerm } from "@localization/utils/localize.js";
import { ReturnType } from "@returns/types/return.types.js";
import type {
  ApproveReturnModalData,
  ApproveReturnModalValue,
} from "@returns/modals/approve-return-modal.token.js";

@customElement("merchello-approve-return-modal")
export class MerchelloApproveReturnModalElement extends UmbModalBaseElement<
  ApproveReturnModalData,
  ApproveReturnModalValue
> {
  @state() private _returnType: ReturnType = ReturnType.Refund;
  @state() private _carrier = "";
  @state() private _trackingNumber = "";
  @state() private _staffNotes = "";
  @state() private _isSaving = false;
  @state() private _errorMessage: string | null = null;

  override connectedCallback(): void {
    super.connectedCallback();
    const ret = this.data?.returnData;
    if (ret) {
      this._returnType = ret.returnType;
      this._carrier = ret.carrier ?? "";
      this._trackingNumber = ret.trackingNumber ?? "";
      this._staffNotes = ret.staffNotes ?? "";
    }
  }

  private async _handleSubmit(e: Event): Promise<void> {
    e.preventDefault();
    const ret = this.data?.returnData;
    if (this._isSaving || !ret) return;

    this._isSaving = true;
    this._errorMessage = null;

    const { data, error } = await MerchelloApi.approveReturn(ret.id, {
      returnType: this._returnType,
      carrier: this._carrier.trim() || null,
      trackingNumber: this._trackingNumber.trim() || null,
      staffNotes: this._staffNotes.trim() || null,
    });

    if (!this.isConnected) return;
    this._isSaving = false;

    if (error || !data) {
      this._errorMessage =
        error?.message ||
        localizeTerm(this, "merchelloReturns_failedToApproveReturn", "Failed to approve return.");
      return;
    }

    this.value = { approved: true, returnData: data };
    this.modalContext?.submit();
  }

  private _handleCancel(): void {
    this.modalContext?.reject();
  }

  override render() {
    const ret = this.data?.returnData;
    const headline = ret
      ? localizeTerm(this, "merchelloReturns_approveReturnHeadline", "Approve Return %0%", ret.rmaNumber)
      : localizeTerm(this, "merchelloReturns_approveReturnTitle", "Approve Return");

    const returnTypeOptions = [
      {
        name: localizeTerm(this, "merchelloReturns_typeRefund", "Refund to original payment"),
        value: String(ReturnType.Refund),
        selected: this._returnType === ReturnType.Refund,
      },
      {
        name: localizeTerm(this, "merchelloReturns_typeStoreCredit", "Store Credit (Gift Card)"),
        value: String(ReturnType.StoreCredit),
        selected: this._returnType === ReturnType.StoreCredit,
      },
      {
        name: localizeTerm(this, "merchelloReturns_typeExchange", "Exchange"),
        value: String(ReturnType.Exchange),
        selected: this._returnType === ReturnType.Exchange,
      },
    ];

    return html`
      <umb-body-layout headline=${headline}>
        <div id="main">
          ${this._errorMessage
            ? html`<div class="error-banner" role="alert"><uui-icon name="icon-alert"></uui-icon><span>${this._errorMessage}</span></div>`
            : nothing}

          <uui-box>
            <uui-form>
              <form id="approve-return-form" @submit=${this._handleSubmit}>
                <uui-form-layout-item>
                  <uui-label slot="label" for="approve-resolution">
                    ${localizeTerm(this, "merchelloReturns_resolutionTypeLabel", "Resolution Type")}
                  </uui-label>
                  <uui-select
                    id="approve-resolution"
                    label=${localizeTerm(this, "merchelloReturns_resolutionTypeLabel", "Resolution Type")}
                    .options=${returnTypeOptions}
                    @change=${(e: Event) =>
                      (this._returnType = Number((e.target as HTMLSelectElement).value) as ReturnType)}
                  ></uui-select>
                </uui-form-layout-item>

                <uui-form-layout-item>
                  <uui-label slot="label" for="approve-carrier">
                    ${localizeTerm(this, "merchelloReturns_returnCarrierLabel", "Return Carrier (Optional)")}
                  </uui-label>
                  <uui-input
                    id="approve-carrier"
                    label=${localizeTerm(this, "merchelloReturns_returnCarrierLabel", "Return Carrier (Optional)")}
                    placeholder=${localizeTerm(this, "merchelloReturns_carrierPlaceholder", "e.g., UPS, Royal Mail, DHL")}
                    .value=${this._carrier}
                    @input=${(e: Event) => (this._carrier = (e.target as HTMLInputElement).value)}
                  ></uui-input>
                </uui-form-layout-item>

                <uui-form-layout-item>
                  <uui-label slot="label" for="approve-tracking">
                    ${localizeTerm(this, "merchelloReturns_returnTrackingLabel", "Return Tracking Number (Optional)")}
                  </uui-label>
                  <uui-input
                    id="approve-tracking"
                    label=${localizeTerm(this, "merchelloReturns_returnTrackingLabel", "Return Tracking Number (Optional)")}
                    .value=${this._trackingNumber}
                    @input=${(e: Event) => (this._trackingNumber = (e.target as HTMLInputElement).value)}
                  ></uui-input>
                </uui-form-layout-item>

                <uui-form-layout-item>
                  <uui-label slot="label" for="approve-notes">
                    ${localizeTerm(this, "merchelloReturns_staffNotesLabel", "Staff Notes (Internal)")}
                  </uui-label>
                  <uui-textarea
                    id="approve-notes"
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
            form="approve-return-form"
            look="primary"
            color="positive"
            label=${localizeTerm(this, "merchelloReturns_approveReturnButton", "Approve Return")}
            .state=${this._isSaving ? "waiting" : undefined}
            ?disabled=${this._isSaving}
          >
            ${this._isSaving
              ? localizeTerm(this, "merchelloCommon_saving", "Saving...")
              : localizeTerm(this, "merchelloReturns_approveReturnButton", "Approve Return")}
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

export default MerchelloApproveReturnModalElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-approve-return-modal": MerchelloApproveReturnModalElement;
  }
}
