import { html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbModalBaseElement } from "@umbraco-cms/backoffice/modal";
import { umbFocus } from "@umbraco-cms/backoffice/lit-element";
import { MerchelloApi } from "@api/merchello-api.js";
import type { ShippingProviderFieldDto } from "@shipping/types/shipping.types.js";
import { modalLayoutStyles } from "@shared/styles/modal-layout.styles.js";
import {
  hasProviderConnectionTargetChanged,
  isCreatingProviderStoreOverride,
  isMaskedProviderSecret,
  isUsingGlobalProviderSettings,
  toProviderSettingsPayload,
} from "@shared/utils/provider-secret.js";
import type {
  ShippingProviderConfigModalData,
  ShippingProviderConfigModalValue,
} from "@shipping/modals/shipping-provider-config-modal.token.js";
import type { ProviderSettingsSourceChangeDetail } from "@shared/components/provider-settings-source.element.js";
import "@shared/components/provider-settings-source.element.js";
import "@shared/components/load-error.element.js";
import { localizeTerm } from "@localization/utils/localize.js";

@customElement("merchello-shipping-provider-config-modal")
export class MerchelloShippingProviderConfigModalElement extends UmbModalBaseElement<
  ShippingProviderConfigModalData,
  ShippingProviderConfigModalValue
> {
  @state() private _fields: ShippingProviderFieldDto[] = [];
  @state() private _values: Record<string, string> = {};
  @state() private _displayName: string = "";
  @state() private _isEnabled: boolean = true;
  @state() private _isLoading = true;
  @state() private _isSaving = false;
  @state() private _errorMessage: string | null = null;
  @state() private _hasLoadFailed = false;
  @state() private _useGlobalSettings = false;
  @state() private _visibleSecrets: Set<string> = new Set();
  @state() private _savedSecretKeys: Set<string> = new Set();

  #isConnected = false;
  #initialValues: Record<string, string> = {};

  override connectedCallback(): void {
    super.connectedCallback();
    this.#isConnected = true;
    this._loadFields();
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    this.#isConnected = false;
  }

  private async _loadFields(): Promise<void> {
    this._isLoading = true;
    this._errorMessage = null;
    this._hasLoadFailed = false;

    const provider = this.data?.provider;
    const configuration = this.data?.configuration;

    if (!provider) {
      this._errorMessage = localizeTerm(this, "merchelloShipping_noProviderSpecified", "No provider specified");
      this._hasLoadFailed = true;
      this._isLoading = false;
      return;
    }

    // Initialize display name and enabled state
    this._displayName = configuration?.displayName ?? provider.displayName;
    this._isEnabled = configuration?.isEnabled ?? true;

    // Load configuration fields
    const { data, error } = await MerchelloApi.getShippingProviderFields(provider.key);

    // Prevent state updates if component was disconnected during async operation
    if (!this.#isConnected) return;

    if (error) {
      this._errorMessage = error.message;
      this._hasLoadFailed = true;
      this._isLoading = false;
      return;
    }

    this._fields = data ?? [];

    // Initialize values from existing configuration or defaults
    const existingConfig = configuration?.configuration ?? {};
    const isCreatingStoreOverride = isCreatingProviderStoreOverride(configuration);
    this._values = {};
    const savedSecrets = new Set<string>();

    for (const field of this._fields) {
      const rawValue = existingConfig[field.key];
      if ((field.isSensitive || field.fieldType === "Password") && isMaskedProviderSecret(rawValue)) {
        if (!isCreatingStoreOverride) {
          savedSecrets.add(field.key);
        }
        this._values[field.key] = "";
      } else {
        this._values[field.key] = rawValue ?? field.defaultValue ?? "";
      }
    }
    this.#initialValues = { ...this._values };
    this._savedSecretKeys = savedSecrets;
    this._useGlobalSettings = isUsingGlobalProviderSettings(configuration, this._fields);

    this._isLoading = false;
  }

  private _handleValueChange(key: string, value: string): void {
    this._values = { ...this._values, [key]: value };
  }

  private _toggleSecretVisibility(key: string): void {
    const updated = new Set(this._visibleSecrets);
    if (updated.has(key)) {
      updated.delete(key);
    } else {
      updated.add(key);
    }
    this._visibleSecrets = updated;
  }

  private _handleCheckboxChange(key: string, checked: boolean): void {
    this._values = { ...this._values, [key]: checked ? "true" : "false" };
  }

  private _hasEffectiveSavedSecret(key: string): boolean {
    if (!this._savedSecretKeys.has(key)) {
      return false;
    }

    return !hasProviderConnectionTargetChanged(this._fields, this.#initialValues, this._values);
  }

  private async _handleSave(): Promise<void> {
    const provider = this.data?.provider;
    const configuration = this.data?.configuration;

    if (!provider || this._isLoading || this._hasLoadFailed) return;

    this._isSaving = true;
    this._errorMessage = null;

    // Validate required fields (saved masked secrets remain valid when left blank to preserve existing value)
    for (const field of this._useGlobalSettings ? [] : this._fields) {
      if (field.isRequired && !this._values[field.key] && !this._hasEffectiveSavedSecret(field.key)) {
        this._errorMessage = localizeTerm(this, "merchelloShipping_fieldRequired", "%0% is required", field.label);
        this._isSaving = false;
        return;
      }
    }

    try {
      if (configuration) {
        // Update existing provider
        const { error } = await MerchelloApi.updateShippingProvider(configuration.id, {
          displayName: this._displayName,
          isEnabled: this._isEnabled,
          ...toProviderSettingsPayload(configuration, this._fields, this._useGlobalSettings, this._values),
        });

        // Prevent state updates if component was disconnected during async operation
        if (!this.#isConnected) return;

        if (error) {
          this._errorMessage = error.message;
          this._isSaving = false;
          return;
        }
      } else {
        // Create new provider
        const { error } = await MerchelloApi.createShippingProvider({
          providerKey: provider.key,
          displayName: this._displayName,
          isEnabled: this._isEnabled,
          configuration: this._values,
        });

        // Prevent state updates if component was disconnected during async operation
        if (!this.#isConnected) return;

        if (error) {
          this._errorMessage = error.message;
          this._isSaving = false;
          return;
        }
      }

      this._isSaving = false;
      this.value = { isSaved: true };
      this.modalContext?.submit();
    } catch (err) {
      // Prevent state updates if component was disconnected during async operation
      if (!this.#isConnected) return;
      this._errorMessage =
        err instanceof Error
          ? err.message
          : localizeTerm(this, "merchelloShipping_failedToSaveConfiguration", "Failed to save configuration");
      this._isSaving = false;
    }
  }

  private _handleCancel(): void {
    this.modalContext?.reject();
  }

  private _getSelectFieldOptions(field: ShippingProviderFieldDto, currentValue: string): Array<{ name: string; value: string; selected: boolean }> {
    return [
      {
        name: localizeTerm(this, "merchelloShipping_selectPlaceholder", "Select..."),
        value: "",
        selected: !currentValue,
      },
      ...(field.options?.map(opt => ({
        name: opt.label,
        value: opt.value,
        selected: currentValue === opt.value
      })) ?? [])
    ];
  }

  private _getSecretPlaceholder(field: ShippingProviderFieldDto, hasSavedSecret: boolean): string {
    return hasSavedSecret
      ? localizeTerm(this, "merchelloShipping_leaveBlankToKeepSecret", "Leave blank to keep existing secret")
      : (field.placeholder ?? "");
  }

  private _getSecretDescription(field: ShippingProviderFieldDto, value: string, hasSavedSecret: boolean): string {
    const secretHint =
      hasSavedSecret && !value
        ? localizeTerm(
            this,
            "merchelloShipping_secretSavedHint",
            "Saved securely — leave blank to keep existing value, or enter a new value to replace.",
          )
        : "";
    return [field.description, secretHint].filter(Boolean).join(" ");
  }

  private _renderField(field: ShippingProviderFieldDto): unknown {
    const value = this._values[field.key] ?? "";

    switch (field.fieldType) {
      case "Text":
      case "Url":
        return html`
          <umb-property-layout
            label="${field.label}"
            description="${field.description ?? ""}"
            ?mandatory=${field.isRequired}>
            <uui-input
              slot="editor"
              label="${field.label}"
              type="${field.fieldType === "Url" ? "url" : "text"}"
              .value=${value}
              placeholder="${field.placeholder ?? ""}"
              ?required=${field.isRequired}
              @input=${(e: Event) =>
                this._handleValueChange(field.key, (e.target as HTMLInputElement).value)}
            ></uui-input>
          </umb-property-layout>
        `;

      case "Password": {
        const isVisible = this._visibleSecrets.has(field.key);
        const hasSavedSecret = this._hasEffectiveSavedSecret(field.key);
        return html`
          <umb-property-layout
            label="${field.label}"
            description="${this._getSecretDescription(field, value, hasSavedSecret)}"
            ?mandatory=${field.isRequired && !hasSavedSecret}>
            <div slot="editor" class="password-field-wrapper">
              <uui-input
                label="${field.label}"
                type="${isVisible ? "text" : "password"}"
                .value=${value}
                placeholder=${this._getSecretPlaceholder(field, hasSavedSecret)}
                ?required=${field.isRequired && !hasSavedSecret}
                @input=${(e: Event) =>
                  this._handleValueChange(field.key, (e.target as HTMLInputElement).value)}
              ></uui-input>
              <uui-button
                compact
                look="secondary"
                label=${isVisible
                  ? localizeTerm(this, "merchelloShipping_hide", "Hide")
                  : localizeTerm(this, "merchelloShipping_show", "Show")}
                ?disabled=${!value}
                @click=${() => this._toggleSecretVisibility(field.key)}
              >
                <uui-icon name="${isVisible ? "icon-eye-slash" : "icon-eye"}"></uui-icon>
              </uui-button>
            </div>
          </umb-property-layout>
        `;
      }

      case "Textarea": {
        const hasSavedSecret = this._hasEffectiveSavedSecret(field.key);
        return html`
          <umb-property-layout
            label="${field.label}"
            description="${this._getSecretDescription(field, value, hasSavedSecret)}"
            ?mandatory=${field.isRequired && !hasSavedSecret}>
            <uui-textarea
              slot="editor"
              label="${field.label}"
              .value=${value}
              placeholder=${this._getSecretPlaceholder(field, hasSavedSecret)}
              ?required=${field.isRequired && !hasSavedSecret}
              @input=${(e: Event) =>
                this._handleValueChange(field.key, (e.target as HTMLTextAreaElement).value)}
            ></uui-textarea>
          </umb-property-layout>
        `;
      }

      case "Checkbox":
        return html`
          <umb-property-layout
            label="${field.label}"
            description="${field.description ?? ""}">
            <uui-checkbox
              slot="editor"
              label="${field.label}"
              ?checked=${value === "true"}
              @change=${(e: Event) =>
                this._handleCheckboxChange(field.key, (e.target as HTMLInputElement).checked)}
            >
              ${field.label}
            </uui-checkbox>
          </umb-property-layout>
        `;

      case "Select":
        return html`
          <umb-property-layout
            label="${field.label}"
            description="${field.description ?? ""}"
            ?mandatory=${field.isRequired}>
            <uui-select
              slot="editor"
              label="${field.label}"
              .options=${this._getSelectFieldOptions(field, value)}
              ?required=${field.isRequired}
              @change=${(e: Event) =>
                this._handleValueChange(field.key, (e.target as HTMLSelectElement).value)}
            ></uui-select>
          </umb-property-layout>
        `;

      default:
        return nothing;
    }
  }

  override render() {
    const provider = this.data?.provider;
    const isEditing = !!this.data?.configuration;
    const providerLabel = provider?.displayName ?? localizeTerm(this, "merchelloShipping_provider", "Provider");
    const modalHeadline = isEditing
      ? localizeTerm(this, "merchelloShipping_configureNamedProvider", "Configure %0%", providerLabel)
      : localizeTerm(this, "merchelloShipping_installNamedProvider", "Install %0%", providerLabel);
    const saveButtonLabel = isEditing
      ? localizeTerm(this, "merchelloCommon_save", "Save")
      : localizeTerm(this, "merchelloShipping_installProvider", "Install Provider");

    return html`
      <umb-body-layout headline=${modalHeadline}>
        <div id="main">
          ${this._isLoading
            ? html`
                <div class="loading">
                  <uui-loader></uui-loader>
                  <span>${localizeTerm(this, "merchelloShipping_loadingConfiguration", "Loading configuration...")}</span>
                </div>
              `
            : this._hasLoadFailed
              ? html`
                  <merchello-load-error
                    .message=${this._errorMessage ?? ""}
                    @retry=${this._loadFields}
                  ></merchello-load-error>
                `
              : html`
                ${this._errorMessage
                  ? html`
                      <div class="error-message">
                        <uui-icon name="icon-alert"></uui-icon>
                        ${this._errorMessage}
                      </div>
                    `
                  : nothing}

                <uui-box headline=${localizeTerm(this, "merchelloShipping_providerSettings", "Provider Settings")}>
                  <umb-property-layout
                    label=${localizeTerm(this, "merchelloShipping_displayName", "Display Name")}
                    description=${localizeTerm(this, "merchelloShipping_displayNameDescription", "The name shown to customers when selecting shipping")}
                    ?mandatory=${true}>
                    <uui-input
                      ${umbFocus()}
                      slot="editor"
                      label=${localizeTerm(this, "merchelloShipping_displayName", "Display Name")}
                      .value=${this._displayName}
                      required
                      @input=${(e: Event) =>
                        (this._displayName = (e.target as HTMLInputElement).value)}
                    ></uui-input>
                  </umb-property-layout>

                  <umb-property-layout
                    label=${localizeTerm(this, "merchelloCommon_enabled", "Enabled")}
                    description=${localizeTerm(this, "merchelloShipping_enabledProviderDescription", "When enabled, this shipping provider will be active and available for use")}>
                    <uui-checkbox
                      slot="editor"
                      label=${localizeTerm(this, "merchelloCommon_enabled", "Enabled")}
                      ?checked=${this._isEnabled}
                      @change=${(e: Event) =>
                        (this._isEnabled = (e.target as HTMLInputElement).checked)}
                    >
                      ${localizeTerm(this, "merchelloCommon_enabled", "Enabled")}
                    </uui-checkbox>
                  </umb-property-layout>
                </uui-box>

                ${this._fields.length > 0
                  ? html`
                      <uui-box headline=${localizeTerm(this, "merchelloShipping_providerConfiguration", "Provider Configuration")}>
                        <merchello-provider-settings-source
                          .scope=${this.data?.configuration}
                          .fields=${this._fields}
                          ?use-global-settings=${this._useGlobalSettings}
                          @settings-source-change=${(e: CustomEvent<ProviderSettingsSourceChangeDetail>) =>
                            (this._useGlobalSettings = e.detail.useGlobalSettings)}
                        ></merchello-provider-settings-source>
                        ${this._useGlobalSettings ? nothing : this._fields.map((field) => this._renderField(field))}
                      </uui-box>
                    `
                  : nothing}
              `}
        </div>

        <div slot="actions">
          <uui-button
            label=${localizeTerm(this, "merchelloCommon_cancel", "Cancel")}
            look="secondary"
            @click=${this._handleCancel}
            ?disabled=${this._isSaving}
          >
            ${localizeTerm(this, "merchelloCommon_cancel", "Cancel")}
          </uui-button>
          <uui-button
            label=${saveButtonLabel}
            look="primary"
            color="positive"
            @click=${this._handleSave}
            ?disabled=${this._isLoading || this._hasLoadFailed || this._isSaving}
          >
            ${this._isSaving ? html`<uui-loader-circle></uui-loader-circle>` : nothing}
            ${saveButtonLabel}
          </uui-button>
        </div>
      </umb-body-layout>
    `;
  }

  static override readonly styles = [
    modalLayoutStyles,
    css`
    :host {
      display: block;
    }

    #main {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-5);
    }

    .loading {
      display: flex;
      flex-direction: column;
      align-items: center;
      justify-content: center;
      padding: var(--uui-size-layout-2);
      gap: var(--uui-size-space-4);
    }

    .error-message {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
      padding: var(--uui-size-space-3);
      background: var(--uui-color-danger-standalone);
      color: var(--uui-color-danger-contrast);
      border-radius: var(--uui-border-radius);
    }

    uui-box {
      --uui-box-default-padding: var(--uui-size-space-5);
    }

    umb-property-layout uui-input,
    umb-property-layout uui-textarea,
    umb-property-layout uui-select {
      width: 100%;
    }

    .password-field-wrapper {
      display: flex;
      gap: var(--uui-size-space-2);
      align-items: center;
    }

    .password-field-wrapper uui-input {
      flex: 1;
    }

    [slot="actions"] {
      display: flex;
      gap: var(--uui-size-space-2);
      justify-content: flex-end;
    }
  `,
  ];
}

export default MerchelloShippingProviderConfigModalElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-shipping-provider-config-modal": MerchelloShippingProviderConfigModalElement;
  }
}

