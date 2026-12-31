import { html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbModalBaseElement } from "@umbraco-cms/backoffice/modal";
import { MerchelloApi } from "@api/merchello-api.js";
import type { AddressLookupProviderFieldDto } from '@address-lookup-providers/types/address-lookup-providers.types.js';
import { modalLayoutStyles } from "@shared/styles/modal-layout.styles.js";
import {
  isCreatingProviderStoreOverride,
  isMaskedProviderSecret,
  isUsingGlobalProviderSettings,
  toProviderSettingsPayload,
} from "@shared/utils/provider-secret.js";
import type {
  AddressLookupProviderConfigModalData,
  AddressLookupProviderConfigModalValue,
} from "@address-lookup-providers/modals/address-lookup-provider-config-modal.token.js";
import type { ProviderSettingsSourceChangeDetail } from "@shared/components/provider-settings-source.element.js";
import "@shared/components/provider-settings-source.element.js";
import "@shared/components/load-error.element.js";
import { localizeTerm } from "@localization/utils/localize.js";

@customElement("merchello-address-lookup-provider-config-modal")
export class MerchelloAddressLookupProviderConfigModalElement extends UmbModalBaseElement<
  AddressLookupProviderConfigModalData,
  AddressLookupProviderConfigModalValue
> {
  @state() private _fields: AddressLookupProviderFieldDto[] = [];
  @state() private _values: Record<string, string> = {};
  @state() private _isLoading = true;
  @state() private _isSaving = false;
  @state() private _errorMessage: string | null = null;
  @state() private _hasLoadFailed = false;
  @state() private _useGlobalSettings = false;
  @state() private _visibleSecrets: Set<string> = new Set();
  @state() private _savedSecretKeys: Set<string> = new Set();

  #isConnected = false;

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

    if (!provider) {
      this._errorMessage = localizeTerm(
        this,
        "merchelloProviders_noProviderSpecified",
        "No provider specified",
      );
      this._hasLoadFailed = true;
      this._isLoading = false;
      return;
    }

    const { data, error } = await MerchelloApi.getAddressLookupProviderFields(provider.alias);

    if (!this.#isConnected) return;

    if (error) {
      this._errorMessage = error.message;
      this._hasLoadFailed = true;
      this._isLoading = false;
      return;
    }

    this._fields = data ?? [];

    const existingConfig = provider.configuration ?? {};
    const isCreatingStoreOverride = isCreatingProviderStoreOverride(provider);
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
    this._savedSecretKeys = savedSecrets;
    this._useGlobalSettings = isUsingGlobalProviderSettings(provider, this._fields);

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

  private async _handleSave(): Promise<void> {
    const provider = this.data?.provider;
    if (!provider || this._isLoading || this._hasLoadFailed) return;

    this._isSaving = true;
    this._errorMessage = null;

    for (const field of this._useGlobalSettings ? [] : this._fields) {
      if (field.isRequired && !this._values[field.key] && !this._savedSecretKeys.has(field.key)) {
        this._errorMessage = localizeTerm(
          this,
          "merchelloProviders_fieldIsRequired",
          "%0% is required",
          field.label,
        );
        this._isSaving = false;
        return;
      }
    }

    try {
      const { error } = await MerchelloApi.saveAddressLookupProviderSettings(
        provider.alias,
        toProviderSettingsPayload(provider, this._fields, this._useGlobalSettings, this._values),
      );

      if (!this.#isConnected) return;

      if (error) {
        this._errorMessage = error.message;
        this._isSaving = false;
        return;
      }

      this._isSaving = false;
      this.value = { isSaved: true };
      this.modalContext?.submit();
    } catch (err) {
      if (!this.#isConnected) return;
      this._errorMessage =
        err instanceof Error
          ? err.message
          : localizeTerm(
              this,
              "merchelloProviders_failedToSaveConfiguration",
              "Failed to save configuration",
            );
      this._isSaving = false;
    }
  }

  private _handleCancel(): void {
    this.modalContext?.reject();
  }

  private _getSelectFieldOptions(field: AddressLookupProviderFieldDto, currentValue: string): Array<{ name: string; value: string; selected: boolean }> {
    return [
      {
        name: localizeTerm(this, "merchelloProviders_selectPlaceholder", "Select..."),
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

  private _getSecretPlaceholder(field: AddressLookupProviderFieldDto, hasSavedSecret: boolean): string {
    return hasSavedSecret
      ? localizeTerm(this, "merchelloProviders_leaveBlankKeepSecret", "Leave blank to keep existing secret")
      : (field.placeholder ?? "");
  }

  private _renderSecretNote(field: AddressLookupProviderFieldDto, value: string, hasSavedSecret: boolean): unknown {
    return hasSavedSecret && !value
      ? html`<small class="sensitive-note">
          ${localizeTerm(
            this,
            "merchelloProviders_savedSecurelyNote",
            "Saved securely — leave blank to keep existing value, or enter a new value to replace.",
          )}
        </small>`
      : field.isSensitive && value
        ? html`<small class="sensitive-note">
            ${localizeTerm(
              this,
              "merchelloProviders_newValueEncryptedNote",
              "New value will be encrypted when saved.",
            )}
          </small>`
        : nothing;
  }

  private _renderField(field: AddressLookupProviderFieldDto): unknown {
    const value = this._values[field.key] ?? "";

    switch (field.fieldType) {
      case "Text":
      case "Url":
        return html`
          <umb-property-layout
            orientation="vertical"
            label=${field.label}
            description=${field.description ?? ""}
            ?mandatory=${field.isRequired}
          >
            <div slot="editor">
              <uui-input
                id="${field.key}"
                label="${field.label}"
                type="${field.fieldType === "Url" ? "url" : "text"}"
                .value=${value}
                placeholder="${field.placeholder ?? ""}"
                ?required=${field.isRequired}
                @input=${(e: Event) =>
                  this._handleValueChange(field.key, (e.target as HTMLInputElement).value)}
              ></uui-input>
            </div>
          </umb-property-layout>
        `;

      case "Password": {
        const isVisible = this._visibleSecrets.has(field.key);
        const hasSavedSecret = this._savedSecretKeys.has(field.key);
        return html`
          <umb-property-layout
            orientation="vertical"
            label=${field.label}
            description=${field.description ?? ""}
            ?mandatory=${field.isRequired && !hasSavedSecret}
          >
            <div slot="editor">
              <div class="password-field-wrapper">
                <uui-input
                  id="${field.key}"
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
                    ? localizeTerm(this, "merchelloProviders_hideNamed", "Hide %0%", field.label)
                    : localizeTerm(this, "merchelloProviders_showNamed", "Show %0%", field.label)}
                  ?disabled=${!value}
                  @click=${() => this._toggleSecretVisibility(field.key)}
                >
                  <uui-icon name="${isVisible ? "icon-eye-slash" : "icon-eye"}"></uui-icon>
                </uui-button>
              </div>
              ${this._renderSecretNote(field, value, hasSavedSecret)}
            </div>
          </umb-property-layout>
        `;
      }

      case "Textarea": {
        const hasSavedSecret = this._savedSecretKeys.has(field.key);
        return html`
          <umb-property-layout
            orientation="vertical"
            label=${field.label}
            description=${field.description ?? ""}
            ?mandatory=${field.isRequired && !hasSavedSecret}
          >
            <div slot="editor">
              <uui-textarea
                id="${field.key}"
                label="${field.label}"
                .value=${value}
                placeholder=${this._getSecretPlaceholder(field, hasSavedSecret)}
                ?required=${field.isRequired && !hasSavedSecret}
                @input=${(e: Event) =>
                  this._handleValueChange(field.key, (e.target as HTMLTextAreaElement).value)}
              ></uui-textarea>
              ${this._renderSecretNote(field, value, hasSavedSecret)}
            </div>
          </umb-property-layout>
        `;
      }

      case "Checkbox":
        return html`
          <umb-property-layout
            orientation="vertical"
            label=${field.label}
            description=${field.description ?? ""}
          >
            <div slot="editor">
              <uui-checkbox
                id="${field.key}"
                label="${field.label}"
                .checked=${value === "true"}
                @change=${(e: Event) =>
                  this._handleCheckboxChange(field.key, (e.target as HTMLInputElement).checked)}
              >
                ${field.label}
              </uui-checkbox>
            </div>
          </umb-property-layout>
        `;

      case "Select":
        return html`
          <umb-property-layout
            orientation="vertical"
            label=${field.label}
            description=${field.description ?? ""}
            ?mandatory=${field.isRequired}
          >
            <div slot="editor">
              <uui-select
                id="${field.key}"
                label="${field.label}"
                .options=${this._getSelectFieldOptions(field, value)}
                ?required=${field.isRequired}
                @change=${(e: Event) =>
                  this._handleValueChange(field.key, (e.target as HTMLSelectElement).value)}
              ></uui-select>
            </div>
          </umb-property-layout>
        `;

      case "Number":
      case "Currency":
      case "Percentage":
        return html`
          <umb-property-layout
            orientation="vertical"
            label=${field.label}
            description=${field.description ?? ""}
            ?mandatory=${field.isRequired}
          >
            <div slot="editor">
              <uui-input
                id="${field.key}"
                label="${field.label}"
                type="number"
                step=${field.fieldType === "Number" ? "1" : "0.01"}
                .value=${value}
                placeholder="${field.placeholder ?? ""}"
                ?required=${field.isRequired}
                @input=${(e: Event) =>
                  this._handleValueChange(field.key, (e.target as HTMLInputElement).value)}
              ></uui-input>
            </div>
          </umb-property-layout>
        `;

      default:
        return nothing;
    }
  }

  private _formatSupportedCountries(): string | null {
    if (!this.data?.provider) return null;
    const countries = this.data.provider.supportedCountries;
    if (!countries || countries.length === 0) {
      return localizeTerm(this, "merchelloAddressLookup_allCountries", "All countries");
    }
    if (countries.some((c) => c === "*")) {
      return localizeTerm(this, "merchelloAddressLookup_allCountries", "All countries");
    }
    return countries.join(", ");
  }

  override render() {
    const provider = this.data?.provider;
    const supportedCountries = this._formatSupportedCountries();
    const providerName =
      provider?.displayName ??
      localizeTerm(this, "merchelloProviders_providerFallback", "Provider");
    const providerTarget =
      provider?.displayName ??
      localizeTerm(this, "merchelloProviders_thisProviderFallback", "this provider");

    return html`
      <umb-body-layout
        headline=${localizeTerm(
          this,
          "merchelloProviders_configureNamed",
          "Configure %0%",
          providerName,
        )}
      >
        <div id="main">
          ${this._isLoading
            ? html`
                <div class="loading">
                  <uui-loader></uui-loader>
                  <span>
                    ${localizeTerm(
                      this,
                      "merchelloProviders_loadingConfiguration",
                      "Loading configuration...",
                    )}
                  </span>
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

                ${provider?.setupInstructions
                  ? html`
                      <div class="info-banner">
                        <uui-icon name="icon-info"></uui-icon>
                        <div>
                          <strong>${localizeTerm(this, "merchelloAddressLookup_setup", "Setup")}</strong>
                          <p>${provider.setupInstructions}</p>
                        </div>
                      </div>
                    `
                  : nothing}

                ${supportedCountries
                  ? html`
                      <div class="meta-row">
                        <span class="meta-label">
                          ${localizeTerm(
                            this,
                            "merchelloAddressLookup_supportedCountries",
                            "Supported countries",
                          )}
                        </span>
                        <span class="meta-value">${supportedCountries}</span>
                      </div>
                    `
                  : nothing}

                ${this._fields.length > 0
                  ? html`
                      <p class="section-description">
                        ${localizeTerm(
                          this,
                          "merchelloProviders_configureSettingsFor",
                          "Configure the settings for %0%.",
                          providerTarget,
                        )}
                      </p>
                      <merchello-provider-settings-source
                        .scope=${provider}
                        .fields=${this._fields}
                        ?use-global-settings=${this._useGlobalSettings}
                        @settings-source-change=${(e: CustomEvent<ProviderSettingsSourceChangeDetail>) =>
                          (this._useGlobalSettings = e.detail.useGlobalSettings)}
                      ></merchello-provider-settings-source>
                      ${this._useGlobalSettings ? nothing : this._fields.map((field) => this._renderField(field))}
                    `
                  : html`
                      <p class="no-fields">
                        ${localizeTerm(
                          this,
                          "merchelloProviders_noConfigurationRequired",
                          "This provider does not require any configuration.",
                        )}
                      </p>
                    `}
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
            label=${localizeTerm(this, "merchelloCommon_save", "Save")}
            look="primary"
            color="positive"
            @click=${this._handleSave}
            ?disabled=${this._isLoading || this._hasLoadFailed || this._isSaving || this._fields.length === 0}
          >
            ${this._isSaving ? html`<uui-loader-circle></uui-loader-circle>` : nothing}
            ${localizeTerm(this, "merchelloCommon_save", "Save")}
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
      margin-bottom: var(--uui-size-space-4);
    }

    .info-banner {
      display: flex;
      gap: var(--uui-size-space-3);
      padding: var(--uui-size-space-3);
      background: var(--uui-color-surface-alt);
      border-radius: var(--uui-border-radius);
      margin-bottom: var(--uui-size-space-4);
      color: var(--uui-color-text);
    }

    .info-banner uui-icon {
      font-size: 1.2rem;
      color: var(--uui-color-interactive);
    }

    .info-banner p {
      margin: 4px 0 0 0;
      color: var(--uui-color-text-alt);
      font-size: 0.875rem;
    }

    .meta-row {
      display: flex;
      gap: var(--uui-size-space-2);
      align-items: baseline;
      margin-bottom: var(--uui-size-space-4);
    }

    .meta-label {
      font-size: 0.75rem;
      font-weight: 600;
      color: var(--uui-color-text-alt);
      text-transform: uppercase;
      letter-spacing: 0.04em;
    }

    .meta-value {
      font-size: 0.875rem;
      color: var(--uui-color-text);
    }

    .section-description {
      color: var(--uui-color-text-alt);
      margin-bottom: var(--uui-size-space-4);
    }

    .no-fields {
      color: var(--uui-color-text-alt);
      font-style: italic;
    }

    .form-field {
      margin-bottom: var(--uui-size-space-4);
    }

    .form-field label {
      display: block;
      font-weight: 600;
      margin-bottom: var(--uui-size-space-1);
    }

    .field-description {
      margin: 0 0 var(--uui-size-space-2) 0;
      font-size: 0.875rem;
      color: var(--uui-color-text-alt);
    }

    .checkbox-field .field-description {
      margin-inline-start: var(--uui-size-space-5);
    }

    .password-field-wrapper {
      display: flex;
      gap: var(--uui-size-space-2);
      align-items: center;
    }

    .password-field-wrapper uui-input {
      flex: 1;
    }

    .sensitive-note {
      display: block;
      margin-top: var(--uui-size-space-1);
      font-size: 0.75rem;
      color: var(--uui-color-text-alt);
    }

    uui-input,
    uui-textarea,
    uui-select {
      width: 100%;
    }

    [slot="actions"] {
      display: flex;
      gap: var(--uui-size-space-2);
      justify-content: flex-end;
    }
  `,
  ];
}

export default MerchelloAddressLookupProviderConfigModalElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-address-lookup-provider-config-modal": MerchelloAddressLookupProviderConfigModalElement;
  }
}

