import { html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbModalBaseElement } from "@umbraco-cms/backoffice/modal";
import { umbFocus } from "@umbraco-cms/backoffice/lit-element";
import { MerchelloApi } from "@api/merchello-api.js";
import type {
  FulfilmentProviderConfigurationDto,
  FulfilmentProviderFieldDto,
  InventorySyncMode,
} from "@fulfilment-providers/types/fulfilment-providers.types.js";
import { markdownContentStyles } from "@shared/styles/markdown-content.styles.js";
import { modalLayoutStyles } from "@shared/styles/modal-layout.styles.js";
import {
  hasProviderConnectionTargetChanged,
  isCreatingProviderStoreOverride,
  isMaskedProviderSecret,
  isUsingGlobalProviderSettings,
  toProviderSettingsPayload,
} from "@shared/utils/provider-secret.js";
import { renderSafeMarkdownFragment } from "@shared/utils/sanitize-markdown.js";
import type {
  FulfilmentProviderConfigModalData,
  FulfilmentProviderConfigModalValue,
} from "@fulfilment-providers/modals/fulfilment-provider-config-modal.token.js";
import type { ProviderSettingsSourceChangeDetail } from "@shared/components/provider-settings-source.element.js";
import "@shared/components/provider-settings-source.element.js";
import "@shared/components/load-error.element.js";
import { localizeTerm } from "@localization/utils/localize.js";

const SUPPLIER_DIRECT_PROVIDER_KEY = "supplier-direct";

@customElement("merchello-fulfilment-provider-config-modal")
export class MerchelloFulfilmentProviderConfigModalElement extends UmbModalBaseElement<
  FulfilmentProviderConfigModalData,
  FulfilmentProviderConfigModalValue
> {
  @state() private _fields: FulfilmentProviderFieldDto[] = [];
  @state() private _values: Record<string, string> = {};
  @state() private _displayName = "";
  @state() private _isEnabled = true;
  @state() private _inventorySyncMode: InventorySyncMode = 0; // Full
  @state() private _isLoading = true;
  @state() private _isSaving = false;
  @state() private _errorMessage: string | null = null;
  @state() private _hasLoadFailed = false;
  @state() private _useGlobalSettings = false;
  @state() private _visibleSecrets: Set<string> = new Set();
  @state() private _savedSecretKeys: Set<string> = new Set();
  @state() private _configuration?: FulfilmentProviderConfigurationDto;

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
    const configured = this.data?.configured;

    if (!provider) {
      this._errorMessage = localizeTerm(this, "merchelloFulfilment_noProviderSpecified", "No provider specified");
      this._hasLoadFailed = true;
      this._isLoading = false;
      return;
    }

    // Initialize display name, enabled state, and sync mode
    this._displayName = configured?.displayName ?? provider.displayName;
    this._isEnabled = configured?.isEnabled ?? true;
    this._inventorySyncMode = configured?.inventorySyncMode ?? 0;
    let existingConfig: Record<string, string> = {};

    // Load existing persisted configuration values when editing.
    // The list endpoint does not include field values.
    if (configured?.configurationId) {
      const configurationResult = await MerchelloApi.getFulfilmentProviderConfiguration(
        configured.configurationId,
      );

      if (!this.#isConnected) return;

      const configuration = configurationResult.data;
      if (!configuration) {
        this._errorMessage = configurationResult.error?.message ?? null;
        this._hasLoadFailed = true;
        this._isLoading = false;
        return;
      }

      this._configuration = configuration;
      this._displayName = configuration.displayName;
      this._isEnabled = configuration.isEnabled;
      this._inventorySyncMode = configuration.inventorySyncMode;
      existingConfig = configuration.configuration ?? {};
    }
    const isCreatingStoreOverride = isCreatingProviderStoreOverride(this._configuration);

    const fieldsResult = await MerchelloApi.getFulfilmentProviderFields(provider.key);

    if (!this.#isConnected) return;

    if (fieldsResult.error) {
      this._errorMessage = fieldsResult.error.message;
      this._hasLoadFailed = true;
      this._isLoading = false;
      return;
    }

    this._fields = fieldsResult.data ?? [];
    // Initialize values from existing configuration or defaults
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
    this._useGlobalSettings = isUsingGlobalProviderSettings(this._configuration, this._fields);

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
    const configured = this.data?.configured;

    if (!provider || this._isLoading || this._hasLoadFailed) return;

    this._isSaving = true;
    this._errorMessage = null;

    // Validate required fields (saved masked secrets remain valid when left blank to preserve existing value)
    for (const field of this._useGlobalSettings ? [] : this._fields) {
      if (field.isRequired && !this._values[field.key] && !this._hasEffectiveSavedSecret(field.key)) {
        this._errorMessage = localizeTerm(this, "merchelloFulfilment_fieldRequired", "%0% is required", field.label);
        this._isSaving = false;
        return;
      }
    }

    try {
      if (configured?.configurationId) {
        // Update existing provider
        const { error } = await MerchelloApi.updateFulfilmentProvider(configured.configurationId, {
          displayName: this._displayName,
          isEnabled: this._isEnabled,
          inventorySyncMode: this._inventorySyncMode,
          ...toProviderSettingsPayload(this._configuration, this._fields, this._useGlobalSettings, this._values),
        });

        if (!this.#isConnected) return;

        if (error) {
          this._errorMessage = error.message;
          this._isSaving = false;
          return;
        }
      } else {
        // Create new provider
        const { error } = await MerchelloApi.createFulfilmentProvider({
          providerKey: provider.key,
          displayName: this._displayName,
          isEnabled: this._isEnabled,
          inventorySyncMode: this._inventorySyncMode,
          configuration: this._values,
        });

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
      if (!this.#isConnected) return;
      this._errorMessage =
        err instanceof Error
          ? err.message
          : localizeTerm(this, "merchelloFulfilment_failedToSaveConfiguration", "Failed to save configuration");
      this._isSaving = false;
    }
  }

  private _handleCancel(): void {
    this.modalContext?.reject();
  }

  private _isSupplierDirectProvider(): boolean {
    return this.data?.provider?.key === SUPPLIER_DIRECT_PROVIDER_KEY;
  }

  private _getSelectFieldOptions(field: FulfilmentProviderFieldDto, currentValue: string): Array<{ name: string; value: string; selected: boolean }> {
    return [
      {
        name: localizeTerm(this, "merchelloFulfilment_selectPlaceholder", "Select..."),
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

  private _getSecretPlaceholder(field: FulfilmentProviderFieldDto, hasSavedSecret: boolean): string {
    return hasSavedSecret
      ? localizeTerm(this, "merchelloFulfilment_leaveBlankToKeepSecret", "Leave blank to keep existing secret")
      : (field.placeholder ?? "");
  }

  private _renderSecretNote(field: FulfilmentProviderFieldDto, value: string, hasSavedSecret: boolean): unknown {
    return hasSavedSecret && !value
      ? html`<small class="sensitive-note">${localizeTerm(this, "merchelloFulfilment_secretSavedHint", "Saved securely — leave blank to keep existing value, or enter a new value to replace.")}</small>`
      : field.isSensitive && value
        ? html`<small class="sensitive-note">${localizeTerm(this, "merchelloFulfilment_newSecretWillBeEncrypted", "New value will be encrypted when saved.")}</small>`
        : nothing;
  }

  private _renderField(field: FulfilmentProviderFieldDto): unknown {
    const value = this._values[field.key] ?? "";

    switch (field.fieldType) {
      case "Text":
      case "Url":
        return html`
          <div class="form-field">
            <label for="${field.key}">${field.label}${field.isRequired ? " *" : ""}</label>
            ${field.description
              ? html`<p class="field-description">${field.description}</p>`
              : nothing}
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
        `;

      case "Number":
        return html`
          <div class="form-field">
            <label for="${field.key}">${field.label}${field.isRequired ? " *" : ""}</label>
            ${field.description
              ? html`<p class="field-description">${field.description}</p>`
              : nothing}
            <uui-input
              id="${field.key}"
              label="${field.label}"
              type="number"
              .value=${value}
              placeholder="${field.placeholder ?? ""}"
              ?required=${field.isRequired}
              @input=${(e: Event) =>
                this._handleValueChange(field.key, (e.target as HTMLInputElement).value)}
            ></uui-input>
          </div>
        `;

      case "Password": {
        const isVisible = this._visibleSecrets.has(field.key);
        const hasSavedSecret = this._hasEffectiveSavedSecret(field.key);
        return html`
          <div class="form-field">
            <label for="${field.key}">${field.label}${field.isRequired ? " *" : ""}</label>
            ${field.description
              ? html`<p class="field-description">${field.description}</p>`
              : nothing}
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
                  ? localizeTerm(this, "merchelloFulfilment_hide", "Hide")
                  : localizeTerm(this, "merchelloFulfilment_show", "Show")}
                ?disabled=${!value}
                @click=${() => this._toggleSecretVisibility(field.key)}
              >
                <uui-icon name="${isVisible ? "icon-eye-slash" : "icon-eye"}"></uui-icon>
              </uui-button>
            </div>
            ${this._renderSecretNote(field, value, hasSavedSecret)}
          </div>
        `;
      }

      case "Textarea": {
        const hasSavedSecret = this._hasEffectiveSavedSecret(field.key);
        return html`
          <div class="form-field">
            <label for="${field.key}">${field.label}${field.isRequired ? " *" : ""}</label>
            ${field.description
              ? html`<p class="field-description">${field.description}</p>`
              : nothing}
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
        `;
      }

      case "Checkbox":
        return html`
          <div class="form-field checkbox-field">
            <uui-checkbox
              id="${field.key}"
              label="${field.label}"
              ?checked=${value === "true"}
              @change=${(e: Event) =>
                this._handleCheckboxChange(field.key, (e.target as HTMLInputElement).checked)}
            >
              ${field.label}
            </uui-checkbox>
            ${field.description
              ? html`<p class="field-description">${field.description}</p>`
              : nothing}
          </div>
        `;

      case "Select":
        return html`
          <div class="form-field">
            <label for="${field.key}">${field.label}${field.isRequired ? " *" : ""}</label>
            ${field.description
              ? html`<p class="field-description">${field.description}</p>`
              : nothing}
            <uui-select
              id="${field.key}"
              label="${field.label}"
              .options=${this._getSelectFieldOptions(field, value)}
              ?required=${field.isRequired}
              @change=${(e: Event) =>
                this._handleValueChange(field.key, (e.target as HTMLSelectElement).value)}
            ></uui-select>
          </div>
        `;

      default:
        return nothing;
    }
  }

  override render() {
    const provider = this.data?.provider;
    const isEditing = !!this.data?.configured;
    const providerLabel = provider?.displayName ?? localizeTerm(this, "merchelloFulfilment_provider", "Provider");
    const modalHeadline = isEditing
      ? localizeTerm(this, "merchelloFulfilment_configureNamedProvider", "Configure %0%", providerLabel)
      : localizeTerm(this, "merchelloFulfilment_installNamedProvider", "Install %0%", providerLabel);
    const saveButtonLabel = isEditing
      ? localizeTerm(this, "merchelloCommon_save", "Save")
      : localizeTerm(this, "merchelloFulfilment_installProvider", "Install Provider");

    return html`
      <umb-body-layout headline=${modalHeadline}>
        <div id="main">
          ${this._isLoading
            ? html`
                <div class="loading">
                  <uui-loader></uui-loader>
                  <span>${localizeTerm(this, "merchelloFulfilment_loadingConfiguration", "Loading configuration...")}</span>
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
                      <div class="setup-instructions markdown-content">
                        ${renderSafeMarkdownFragment(provider.setupInstructions, { openLinksInNewTab: true })}
                      </div>
                    `
                  : nothing}

                <div class="form-field">
                  <label for="displayName">${localizeTerm(this, "merchelloFulfilment_displayName", "Display Name")} *</label>
                  <p class="field-description">
                    ${localizeTerm(this, "merchelloFulfilment_displayNameDescription", "The name shown in the backoffice for this provider configuration.")}
                  </p>
                  <uui-input
                    ${umbFocus()}
                    id="displayName"
                    label=${localizeTerm(this, "merchelloFulfilment_displayName", "Display Name")}
                    .value=${this._displayName}
                    required
                    @input=${(e: Event) =>
                      (this._displayName = (e.target as HTMLInputElement).value)}
                  ></uui-input>
                </div>

                <div class="form-field checkbox-field">
                  <uui-checkbox
                    id="isEnabled"
                    label=${localizeTerm(this, "merchelloCommon_enabled", "Enabled")}
                    ?checked=${this._isEnabled}
                    @change=${(e: Event) =>
                      (this._isEnabled = (e.target as HTMLInputElement).checked)}
                  >
                    ${localizeTerm(this, "merchelloCommon_enabled", "Enabled")}
                  </uui-checkbox>
                  <p class="field-description">
                    ${localizeTerm(this, "merchelloFulfilment_enabledDescription", "When enabled, this provider can be used for fulfilment operations.")}
                  </p>
                </div>

                <div class="form-field">
                  <label for="inventorySyncMode">${localizeTerm(this, "merchelloFulfilment_inventorySyncMode", "Inventory Sync Mode")}</label>
                  <p class="field-description">
                    ${localizeTerm(this, "merchelloFulfilment_inventorySyncModeDescription", "How inventory updates from this provider should be applied.")}
                  </p>
                  <uui-select
                    id="inventorySyncMode"
                    label=${localizeTerm(this, "merchelloFulfilment_inventorySyncMode", "Inventory Sync Mode")}
                    .options=${[
                      {
                        name: localizeTerm(this, "merchelloFulfilment_syncModeFull", "Full - Replace inventory levels"),
                        value: "0",
                        selected: this._inventorySyncMode === 0,
                      },
                      {
                        name: localizeTerm(this, "merchelloFulfilment_syncModeDelta", "Delta - Apply adjustments"),
                        value: "1",
                        selected: this._inventorySyncMode === 1,
                      },
                    ]}
                    @change=${(e: Event) =>
                      (this._inventorySyncMode = parseInt((e.target as HTMLSelectElement).value) as InventorySyncMode)}
                  ></uui-select>
                </div>

                ${this._isSupplierDirectProvider()
                  ? html`
                      <div class="info-message">
                        <uui-icon name="icon-info"></uui-icon>
                        <div>
                          ${localizeTerm(
                            this,
                            "merchelloFulfilment_supplierDirectConfigNotice",
                            "Supplier Direct has no shared delivery defaults in this modal. Go to Suppliers in the sidebar, edit a supplier, then set that supplier's Supplier Direct Profile (Email / FTP / SFTP).",
                          )}
                        </div>
                      </div>
                    `
                  : nothing}

                ${this._fields.length > 0
                  ? html`
                      <hr />
                      <h3>${localizeTerm(this, "merchelloFulfilment_providerConfiguration", "Provider Configuration")}</h3>
                      <merchello-provider-settings-source
                        .scope=${this._configuration}
                        .fields=${this._fields}
                        ?use-global-settings=${this._useGlobalSettings}
                        @settings-source-change=${(e: CustomEvent<ProviderSettingsSourceChangeDetail>) =>
                          (this._useGlobalSettings = e.detail.useGlobalSettings)}
                      ></merchello-provider-settings-source>
                      ${this._useGlobalSettings ? nothing : this._fields.map((field) => this._renderField(field))}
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
    markdownContentStyles,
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

    .setup-instructions {
      padding: var(--uui-size-space-4);
      background: var(--uui-color-surface-alt);
      border: 1px solid var(--uui-color-border);
      border-radius: var(--uui-border-radius);
      margin-bottom: var(--uui-size-space-4);
      font-size: 0.875rem;
      overflow-wrap: anywhere;
    }

    .info-message {
      display: flex;
      align-items: flex-start;
      gap: var(--uui-size-space-2);
      padding: var(--uui-size-space-3);
      background: var(--uui-color-positive-standalone);
      color: var(--uui-color-positive-contrast);
      border-radius: var(--uui-border-radius);
      margin-bottom: var(--uui-size-space-4);
    }

    h3 {
      margin: var(--uui-size-space-4) 0;
      font-size: 1rem;
      font-weight: 600;
    }

    hr {
      border: none;
      border-top: 1px solid var(--uui-color-border);
      margin: var(--uui-size-space-5) 0;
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

export default MerchelloFulfilmentProviderConfigModalElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-fulfilment-provider-config-modal": MerchelloFulfilmentProviderConfigModalElement;
  }
}

