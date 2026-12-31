import { html, css } from "@umbraco-cms/backoffice/external/lit";
import { customElement } from "@umbraco-cms/backoffice/external/lit";
import { UmbModalBaseElement } from "@umbraco-cms/backoffice/modal";
import type { CustomerDeletedModalData } from "@customers/modals/customer-deleted-modal.token.js";
import { modalLayoutStyles } from "@shared/styles/modal-layout.styles.js";
import { localizeTerm } from "@localization/utils/localize.js";

/** Says that a customer was deleted, and what is left for staff to do. */
@customElement("merchello-customer-deleted-modal")
export class MerchelloCustomerDeletedModalElement extends UmbModalBaseElement<CustomerDeletedModalData, undefined> {
  private _handleClose(): void {
    this.modalContext?.submit();
  }

  override render(): unknown {
    const closeLabel = localizeTerm(this, "merchelloCommon_close", "Close");
    return html`
      <umb-body-layout headline=${localizeTerm(this, "merchelloCustomers_customerDeletedHeadline", "Customer deleted")}>
        <div id="main">
          <p>${localizeTerm(this, "merchelloCustomers_customerDeletedMessage", "The customer record has been permanently deleted.")}</p>
          <div class="warning-banner" role="alert">
            <uui-icon name="icon-alert"></uui-icon>
            <div>
              <strong>${localizeTerm(this, "merchelloCustomers_warnings", "Warnings")}</strong>
              <ul>
                ${(this.data?.warnings ?? []).map((warning) => html`<li>${warning}</li>`)}
              </ul>
            </div>
          </div>
        </div>
        <uui-button slot="actions" label=${closeLabel} look="primary" @click=${this._handleClose}>${closeLabel}</uui-button>
      </umb-body-layout>
    `;
  }

  static override readonly styles = [
    modalLayoutStyles,
    css`
      p {
        margin: 0;
      }

      .warning-banner {
        display: flex;
        align-items: flex-start;
        gap: var(--uui-size-space-2);
        padding: var(--uui-size-space-3);
        border: 1px solid var(--merchello-color-warning-status-background, #8a6500);
        border-inline-start-width: 4px;
        border-radius: var(--uui-border-radius);
        background: color-mix(in srgb, var(--uui-color-warning) 14%, var(--uui-color-surface));
        color: var(--uui-color-text);
        overflow-wrap: anywhere;
      }

      .warning-banner uui-icon {
        color: var(--merchello-color-warning-status-background, #8a6500);
        flex-shrink: 0;
      }

      .warning-banner ul {
        margin: var(--uui-size-space-1) 0 0 0;
        padding-inline-start: var(--uui-size-space-4);
      }
    `,
  ];
}

export default MerchelloCustomerDeletedModalElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-customer-deleted-modal": MerchelloCustomerDeletedModalElement;
  }
}
