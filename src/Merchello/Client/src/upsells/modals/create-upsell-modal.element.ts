import { html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbModalBaseElement } from "@umbraco-cms/backoffice/modal";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import { umbFocus } from "@umbraco-cms/backoffice/lit-element";
import { MerchelloApi } from "@api/merchello-api.js";
import { UpsellDisplayLocation } from "@upsells/types/upsell.types.js";
import type { CreateUpsellModalData, CreateUpsellModalValue } from "@upsells/modals/create-upsell-modal.token.js";
import { modalLayoutStyles } from "@shared/styles/modal-layout.styles.js";
import { localizeTerm } from "@localization/utils/localize.js";

@customElement("merchello-create-upsell-modal")
export class MerchelloCreateUpsellModalElement extends UmbModalBaseElement<
  CreateUpsellModalData,
  CreateUpsellModalValue
> {
  @state() private _name = "";
  @state() private _heading = "";
  @state() private _isSaving = false;
  @state() private _validationError: string | null = null;

  private readonly _formId = "MerchelloCreateUpsellForm";

  #notificationContext?: UmbNotificationContext;

  constructor() {
    super();
    this.consumeContext(UMB_NOTIFICATION_CONTEXT, (context) => {
      this.#notificationContext = context;
    });
  }

  private _handleNameInput(e: Event): void {
    this._name = (e.target as HTMLInputElement).value;
    if (this._validationError && this._name.trim()) {
      this._validationError = null;
    }
  }

  private _handleHeadingInput(e: Event): void {
    this._heading = (e.target as HTMLInputElement).value;
  }

  private _handleClose(): void {
    this._rejectModal();
  }

  private _handleSubmit(event: Event): void {
    event.preventDefault();
    if (!this._name.trim()) {
      this._validationError = localizeTerm(this, "merchelloUpsells_validationUpsellNameRequired", "Upsell name is required.");
      return;
    }

    const form = event.currentTarget as HTMLFormElement;
    if (!form.checkValidity()) {
      form.reportValidity();
      return;
    }

    void this._handleCreate();
  }

  private async _handleCreate(): Promise<void> {
    const trimmedName = this._name.trim();
    if (!trimmedName || this._isSaving) return;

    this._isSaving = true;
    this._validationError = null;

    const { data, error } = await MerchelloApi.createUpsell({
      name: trimmedName,
      heading: this._heading.trim() || trimmedName,
      displayLocation: UpsellDisplayLocation.Checkout,
    });

    if (!this.isConnected) return;
    this._isSaving = false;

    if (error) {
      this.#notificationContext?.peek("danger", {
        data: { headline: localizeTerm(this, "merchelloStatus_error", "Error"), message: error.message },
      });
      return;
    }

    if (data?.id) {
      this.#notificationContext?.peek("positive", {
        data: {
          headline: localizeTerm(this, "merchelloUpsells_createdHeadline", "Upsell created"),
          message: localizeTerm(this, "merchelloUpsells_createdQuotedMessage", "\"%0%\" has been created", trimmedName),
        },
      });
      this.value = { id: data.id };
      this._submitModal();
    }
  }

  override render() {
    return html`
      <uui-dialog-layout headline=${localizeTerm(this, "merchelloUpsells_createUpsellHeadline", "Create Upsell")}>
        <uui-form>
          <form id=${this._formId} @submit=${this._handleSubmit}>
            <uui-form-layout-item>
              <uui-label slot="label" for="upsell-name" required>${localizeTerm(this, "merchelloCommon_name", "Name")}</uui-label>
              <uui-input
                id="upsell-name"
                name="upsell-name"
                ${umbFocus()}
                .value=${this._name}
                @input=${this._handleNameInput}
                placeholder=${localizeTerm(this, "merchelloUpsells_createNamePlaceholder", "e.g. Accessories Upsell")}
                label=${localizeTerm(this, "merchelloUpsells_upsellName", "Upsell name")}
                required
              ></uui-input>
              ${this._validationError
                ? html`<div class="error-message" role="alert">${this._validationError}</div>`
                : nothing}
            </uui-form-layout-item>

            <uui-form-layout-item>
              <uui-label slot="label" for="upsell-heading">${localizeTerm(this, "merchelloUpsells_heading", "Heading")}</uui-label>
              <uui-input
                id="upsell-heading"
                name="upsell-heading"
                .value=${this._heading}
                @input=${this._handleHeadingInput}
                placeholder=${localizeTerm(this, "merchelloUpsells_createHeadingPlaceholder", "e.g. Frequently bought together")}
                label=${localizeTerm(this, "merchelloUpsells_upsellHeading", "Upsell heading")}
              ></uui-input>
            </uui-form-layout-item>
          </form>
        </uui-form>

        <uui-button
          slot="actions"
          look="secondary"
          label=${localizeTerm(this, "merchelloCommon_cancel", "Cancel")}
          @click=${this._handleClose}
          ?disabled=${this._isSaving}
        >${localizeTerm(this, "merchelloCommon_cancel", "Cancel")}</uui-button>
        <uui-button
          slot="actions"
          form=${this._formId}
          type="submit"
          look="primary"
          color="positive"
          label=${localizeTerm(this, "merchelloCommon_create", "Create")}
          ?disabled=${this._isSaving || !this._name.trim()}
        >
          ${this._isSaving
            ? localizeTerm(this, "merchelloCommon_creating", "Creating...")
            : localizeTerm(this, "merchelloCommon_create", "Create")}
        </uui-button>
      </uui-dialog-layout>
    `;
  }

  static override readonly styles = [
    modalLayoutStyles,
    css`
    form {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-4);
    }

    uui-input {
      width: 100%;
    }

    .error-message {
      margin-top: var(--uui-size-space-1);
      color: var(--uui-color-danger);
      font-size: var(--uui-type-small-size);
    }
  `,
  ];
}

export default MerchelloCreateUpsellModalElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-create-upsell-modal": MerchelloCreateUpsellModalElement;
  }
}
