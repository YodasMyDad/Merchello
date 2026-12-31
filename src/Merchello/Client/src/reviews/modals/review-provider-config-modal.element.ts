import { html, css, nothing, customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbModalBaseElement } from "@umbraco-cms/backoffice/modal";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import { MerchelloApi } from "@api/merchello-api.js";
import { modalLayoutStyles } from "@shared/styles/modal-layout.styles.js";
import {
  hasProviderConnectionTargetChanged,
  isCreatingProviderStoreOverride,
  isMaskedProviderSecret,
  isUsingGlobalProviderSettings,
  toProviderSettingsPayload,
} from "@shared/utils/provider-secret.js";
import type { ProviderSettingsSourceChangeDetail } from "@shared/components/provider-settings-source.element.js";
import "@shared/components/provider-settings-source.element.js";
import "@shared/components/load-error.element.js";
import { localizeTerm } from "@localization/utils/localize.js";
import type { ReviewProviderFieldDto } from "@reviews/types/review.types.js";
import type {
  ReviewProviderConfigModalData,
  ReviewProviderConfigModalValue,
} from "@reviews/modals/review-provider-config-modal.token.js";

@customElement("merchello-review-provider-config-modal")
export class MerchelloReviewProviderConfigModalElement extends UmbModalBaseElement<
  ReviewProviderConfigModalData,
  ReviewProviderConfigModalValue
> {
  @state() private _fields: ReviewProviderFieldDto[] = [];
  @state() private _values: Record<string, string> = {};
  @state() private _savedSecretKeys = new Set<string>();
  @state() private _isLoading = true;
  @state() private _isSaving = false;
  @state() private _errorMessage: string | null = null;
  @state() private _hasLoadFailed = false;
  @state() private _useGlobalSettings = false;

  #notificationContext?: UmbNotificationContext;
  #initialValues: Record<string, string> = {};

  constructor() {
    super();
    this.consumeContext(UMB_NOTIFICATION_CONTEXT, (ctx) => {
      this.#notificationContext = ctx;
    });
  }

  override connectedCallback(): void {
    super.connectedCallback();
    void this._loadFields();
  }

  private async _loadFields(): Promise<void> {
    const provider = this.data?.provider;
    if (!provider) return;

    this._isLoading = true;
    this._errorMessage = null;
    this._hasLoadFailed = false;
    const { data, error } = await MerchelloApi.getReviewProviderFields(provider.alias);
    if (!this.isConnected) return;
    this._isLoading = false;

    if (error) {
      this._errorMessage = error.message;
      this._hasLoadFailed = true;
      return;
    }

    this._fields = data ?? [];
    const isCreatingStoreOverride = isCreatingProviderStoreOverride(provider);
    const initial: Record<string, string> = {};
    const savedSecrets = new Set<string>();
    for (const field of this._fields) {
      const existing = provider.configuration?.[field.key];
      const isPasswordField = field.isSensitive || field.fieldType.toLowerCase() === "password";
      if (isPasswordField && isMaskedProviderSecret(existing)) {
        if (!isCreatingStoreOverride) {
          savedSecrets.add(field.key);
        }
        initial[field.key] = "";
      } else {
        initial[field.key] = existing ?? field.defaultValue ?? "";
      }
    }
    this.#initialValues = { ...initial };
    this._savedSecretKeys = savedSecrets;
    this._useGlobalSettings = isUsingGlobalProviderSettings(provider, this._fields);
    this._values = initial;
  }

  private _updateField(key: string, value: string): void {
    this._values = { ...this._values, [key]: value };
  }

  private _hasEffectiveSavedSecret(key: string): boolean {
    if (!this._savedSecretKeys.has(key)) {
      return false;
    }

    return !hasProviderConnectionTargetChanged(this._fields, this.#initialValues, this._values);
  }

  private async _handleSubmit(e: Event): Promise<void> {
    e.preventDefault();
    const provider = this.data?.provider;
    if (!provider || this._isSaving || this._isLoading || this._hasLoadFailed) return;

    for (const field of this._useGlobalSettings ? [] : this._fields) {
      if (field.isRequired && !this._values[field.key]?.trim() && !this._hasEffectiveSavedSecret(field.key)) {
        this._errorMessage = localizeTerm(
          this,
          "merchelloProviders_fieldIsRequired",
          "%0% is required",
          field.label,
        );
        return;
      }
    }

    this._isSaving = true;
    this._errorMessage = null;
    const { error } = await MerchelloApi.saveReviewProviderSettings(
      provider.alias,
      toProviderSettingsPayload(provider, this._fields, this._useGlobalSettings, this._values),
    );
    if (!this.isConnected) return;
    this._isSaving = false;

    if (error) {
      this._errorMessage = error.message;
      return;
    }

    this.#notificationContext?.peek("positive", {
      data: { message: localizeTerm(this, "merchelloReviews_providerSettingsSaved", "Review provider settings saved.") },
    });
    this.value = { saved: true };
    this._submitModal();
  }

  override render(): unknown {
    const provider = this.data?.provider;
    if (!provider) return nothing;

    return html`
      <umb-body-layout headline=${localizeTerm(this, "merchelloReviews_configureProvider", "Configure %0%", provider.displayName)}>
        <div id="main">
          ${provider.setupInstructions
            ? html`<uui-box><p class="instructions">${provider.setupInstructions}</p></uui-box>`
            : nothing}
          ${this._errorMessage && !this._hasLoadFailed ? html`<div class="error-banner">${this._errorMessage}</div>` : nothing}
          ${this._isLoading
            ? html`<div class="loading"><uui-loader></uui-loader></div>`
            : this._hasLoadFailed
              ? html`
                  <merchello-load-error
                    .message=${this._errorMessage ?? ""}
                    @retry=${this._loadFields}
                  ></merchello-load-error>
                `
              : html`
                <uui-box>
                  <uui-form>
                    <form id="review-provider-config-form" @submit=${this._handleSubmit}>
                      <merchello-provider-settings-source
                        .scope=${provider}
                        .fields=${this._fields}
                        ?use-global-settings=${this._useGlobalSettings}
                        @settings-source-change=${(e: CustomEvent<ProviderSettingsSourceChangeDetail>) =>
                          (this._useGlobalSettings = e.detail.useGlobalSettings)}
                      ></merchello-provider-settings-source>
                      ${this._useGlobalSettings ? nothing : this._fields.map((field) => this._renderField(field))}
                    </form>
                  </uui-form>
                </uui-box>
              `}
        </div>

        <div slot="actions">
          <uui-button
            look="secondary"
            label=${localizeTerm(this, "merchelloReviews_cancel", "Cancel")}
            @click=${() => this._rejectModal()}>
            ${localizeTerm(this, "merchelloReviews_cancel", "Cancel")}
          </uui-button>
          <uui-button
            type="submit"
            form="review-provider-config-form"
            look="primary"
            color="positive"
            label=${localizeTerm(this, "merchelloReviews_save", "Save")}
            ?disabled=${this._isSaving || this._isLoading || this._hasLoadFailed}>
            ${localizeTerm(this, "merchelloReviews_save", "Save")}
          </uui-button>
        </div>
      </umb-body-layout>
    `;
  }

  private _renderField(field: ReviewProviderFieldDto): unknown {
    const val = this._values[field.key] ?? "";
    const typeLower = field.fieldType.toLowerCase();

    if (typeLower === "checkbox" || typeLower === "boolean") {
      return html`
        <uui-form-layout-item>
          <uui-label slot="label">${field.label}</uui-label>
          ${field.description ? html`<span slot="description">${field.description}</span>` : nothing}
          <uui-toggle
            label=${field.label}
            .checked=${val.toLowerCase() === "true"}
            @change=${(e: Event) =>
              this._updateField(field.key, (e.target as HTMLInputElement).checked ? "true" : "false")}>
          </uui-toggle>
        </uui-form-layout-item>
      `;
    }

    if (typeLower === "select" && field.options && field.options.length > 0) {
      return html`
        <uui-form-layout-item>
          <uui-label slot="label" for="field-${field.key}">${field.label}</uui-label>
          ${field.description ? html`<span slot="description">${field.description}</span>` : nothing}
          <uui-select
            id="field-${field.key}"
            label=${field.label}
            .options=${field.options.map((opt) => ({
              name: opt.label,
              value: opt.value,
              selected: opt.value === val,
            }))}
            @change=${(e: Event) => this._updateField(field.key, (e.target as HTMLSelectElement).value)}>
          </uui-select>
        </uui-form-layout-item>
      `;
    }

    const isSavedSecret = this._hasEffectiveSavedSecret(field.key);

    return html`
      <uui-form-layout-item>
        <uui-label slot="label" for="field-${field.key}" ?required=${field.isRequired && !isSavedSecret}>${field.label}</uui-label>
        ${field.description ? html`<span slot="description">${field.description}</span>` : nothing}
        <uui-input
          id="field-${field.key}"
          type=${field.isSensitive || typeLower === "password" ? "password" : "text"}
          label=${field.label}
          placeholder=${isSavedSecret
            ? localizeTerm(
                this,
                "merchelloProviders_leaveBlankKeepSecret",
                "Leave blank to keep existing secret",
              )
            : (field.placeholder ?? "")}
          ?required=${field.isRequired && !isSavedSecret}
          .value=${val}
          @input=${(e: Event) => this._updateField(field.key, (e.target as HTMLInputElement).value)}>
        </uui-input>
      </uui-form-layout-item>
    `;
  }

  static override readonly styles = [
    modalLayoutStyles,
    css`
      .instructions {
        margin: 0;
        color: var(--uui-color-text-alt);
      }

      .loading {
        display: flex;
        justify-content: center;
        padding: var(--uui-size-space-6);
      }

      .error-banner {
        padding: var(--uui-size-space-3) var(--uui-size-space-4);
        background: color-mix(in srgb, var(--uui-color-danger) 12%, transparent);
        color: var(--uui-color-danger);
        border-radius: var(--uui-border-radius);
      }
    `,
  ];
}

export default MerchelloReviewProviderConfigModalElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-review-provider-config-modal": MerchelloReviewProviderConfigModalElement;
  }
}
