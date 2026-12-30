import { html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbModalBaseElement } from "@umbraco-cms/backoffice/modal";
import { umbFocus } from "@umbraco-cms/backoffice/lit-element";
import { MerchelloApi } from "@api/merchello-api.js";
import type { PaymentProviderFieldDto } from '@payment-providers/types/payment-providers.types.js';
import { modalLayoutStyles } from "@shared/styles/modal-layout.styles.js";
import {
  hasProviderConnectionTargetChanged,
  isCreatingProviderStoreOverride,
  isMaskedProviderSecret,
  isUsingGlobalProviderSettings,
  toProviderSettingsPayload,
} from "@shared/utils/provider-secret.js";
import type {
  PaymentProviderConfigModalData,
  PaymentProviderConfigModalValue,
} from "@payment-providers/modals/payment-provider-config-modal.token.js";
import type { ProviderSettingsSourceChangeDetail } from "@shared/components/provider-settings-source.element.js";
import "@shared/components/provider-settings-source.element.js";
import "@shared/components/load-error.element.js";
import { localizeTerm } from "@localization/utils/localize.js";

@customElement("merchello-payment-provider-config-modal")
export class MerchelloPaymentProviderConfigModalElement extends UmbModalBaseElement<
  PaymentProviderConfigModalData,
  PaymentProviderConfigModalValue
> {
  @state() private _fields: PaymentProviderFieldDto[] = [];
  @state() private _values: Record<string, string> = {};
  @state() private _displayName: string = "";
  @state() private _isEnabled: boolean = true;
  @state() private _isTestMode: boolean = true;
  @state() private _isVaultingEnabled: boolean = false;
  @state() private _isLoading = true;
  @state() private _isSaving = false;
  @state() private _errorMessage: string | null = null;
  @state() private _hasLoadFailed = false;
  @state() private _useGlobalSettings = false;
  @state() private _visibleSecrets: Set<string> = new Set();
  @state() private _savedSecretKeys: Set<string> = new Set();

  #isConnected = false;
  #initialIsTestMode = true;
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
    const setting = this.data?.setting;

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

    // Initialize display name, enabled state, and test mode
    this._displayName = setting?.displayName ?? provider.displayName;
    this._isEnabled = setting?.isEnabled ?? true;
    this._isTestMode = setting?.isTestMode ?? true;
    this.#initialIsTestMode = this._isTestMode;
    this._isVaultingEnabled = setting?.isVaultingEnabled ?? false;

    // Load configuration fields
    const { data, error } = await MerchelloApi.getPaymentProviderFields(provider.alias);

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
    const existingConfig = setting?.configuration ?? {};
    const isCreatingStoreOverride = isCreatingProviderStoreOverride(setting);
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
    this._useGlobalSettings = isUsingGlobalProviderSettings(setting, this._fields);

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

    if (this.data?.setting != null && this._isTestMode !== this.#initialIsTestMode) {
      return false;
    }

    return !hasProviderConnectionTargetChanged(this._fields, this.#initialValues, this._values);
  }

  private async _handleSave(): Promise<void> {
    const provider = this.data?.provider;
    const setting = this.data?.setting;

    if (!provider || this._isLoading || this._hasLoadFailed) return;

    this._isSaving = true;
    this._errorMessage = null;

    // Validate required fields (saved masked secrets remain valid when left blank to preserve existing value)
    for (const field of this._useGlobalSettings ? [] : this._fields) {
      if (field.isRequired && !this._values[field.key] && !this._hasEffectiveSavedSecret(field.key)) {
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
      if (setting) {
        // Update existing provider
        const { error } = await MerchelloApi.updatePaymentProvider(setting.id, {
          displayName: this._displayName,
          isEnabled: this._isEnabled,
          // Test mode belongs to the credentials, so a store that uses the global ones cannot change it.
          isTestMode: this._useGlobalSettings ? undefined : this._isTestMode,
          isVaultingEnabled: this._isVaultingEnabled,
          ...toProviderSettingsPayload(setting, this._fields, this._useGlobalSettings, this._values),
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
        const { error } = await MerchelloApi.createPaymentProvider({
          providerAlias: provider.alias,
          displayName: this._displayName,
          isEnabled: this._isEnabled,
          isTestMode: this._isTestMode,
          isVaultingEnabled: this._isVaultingEnabled,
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

  private _getSelectFieldOptions(field: PaymentProviderFieldDto, currentValue: string): Array<{ name: string; value: string; selected: boolean }> {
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

  private _getSecretPlaceholder(field: PaymentProviderFieldDto, hasSavedSecret: boolean): string {
    return hasSavedSecret
      ? localizeTerm(this, "merchelloProviders_leaveBlankKeepSecret", "Leave blank to keep existing secret")
      : (field.placeholder ?? "");
  }

  private _renderSecretNote(field: PaymentProviderFieldDto, value: string, hasSavedSecret: boolean): unknown {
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

  private _renderField(field: PaymentProviderFieldDto): unknown {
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
                  ? localizeTerm(this, "merchelloProviders_hide", "Hide")
                  : localizeTerm(this, "merchelloProviders_show", "Show")}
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

      case "Number":
      case "Percentage":
      case "Currency":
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
              step="any"
              .value=${value}
              placeholder="${field.placeholder ?? ""}"
              ?required=${field.isRequired}
              @input=${(e: Event) =>
                this._handleValueChange(field.key, (e.target as HTMLInputElement).value)}
            ></uui-input>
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

  private _renderTestMode(): unknown {
    if (this._useGlobalSettings) {
      return html`
        <div class="form-field">
          <strong>${localizeTerm(this, "merchelloPayments_testMode", "Test Mode")}</strong>
          <p class="field-description" id="testModeFromGlobal">
            ${localizeTerm(
              this,
              "merchelloProviders_testModeFromGlobal",
              "Test mode belongs to the credentials, so this store follows the global settings.",
            )}
          </p>
        </div>
      `;
    }

    return html`
      <div class="form-field checkbox-field">
        <uui-checkbox
          id="isTestMode"
          label=${localizeTerm(this, "merchelloPayments_testMode", "Test Mode")}
          ?checked=${this._isTestMode}
          @change=${(e: Event) => (this._isTestMode = (e.target as HTMLInputElement).checked)}
        >
          ${localizeTerm(this, "merchelloPayments_testMode", "Test Mode")}
        </uui-checkbox>
        <p class="field-description">
          ${localizeTerm(
            this,
            "merchelloPayments_testModeDescription",
            "When enabled, the provider operates in test/sandbox mode. Disable for live/production transactions.",
          )}
        </p>
      </div>
    `;
  }

  override render() {
    const provider = this.data?.provider;
    const isEditing = !!this.data?.setting;
    const providerName =
      provider?.displayName ??
      localizeTerm(this, "merchelloProviders_providerFallback", "Provider");
    const headline = isEditing
      ? localizeTerm(this, "merchelloProviders_configureNamed", "Configure %0%", providerName)
      : localizeTerm(this, "merchelloPayments_installNamed", "Install %0%", providerName);
    const saveLabel = isEditing
      ? localizeTerm(this, "merchelloCommon_save", "Save")
      : localizeTerm(this, "merchelloPayments_installProvider", "Install Provider");

    return html`
      <umb-body-layout headline=${headline}>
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

                <div class="form-field">
                  <label for="displayName">
                    ${localizeTerm(this, "merchelloPayments_displayName", "Display Name")} *
                  </label>
                  <p class="field-description">
                    ${localizeTerm(
                      this,
                      "merchelloPayments_displayNameDescription",
                      "The name shown to customers during checkout.",
                    )}
                  </p>
                  <uui-input
                    ${umbFocus()}
                    id="displayName"
                    label=${localizeTerm(this, "merchelloPayments_displayName", "Display Name")}
                    .value=${this._displayName}
                    required
                    @input=${(e: Event) =>
                      (this._displayName = (e.target as HTMLInputElement).value)}
                  ></uui-input>
                </div>

                <div class="form-field checkbox-field">
                  <uui-checkbox
                    id="isEnabled"
                    label=${localizeTerm(this, "merchelloPayments_showInCheckout", "Show In Checkout")}
                    ?checked=${this._isEnabled}
                    @change=${(e: Event) =>
                      (this._isEnabled = (e.target as HTMLInputElement).checked)}
                  >
                    ${localizeTerm(this, "merchelloPayments_showInCheckout", "Show In Checkout")}
                  </uui-checkbox>
                  <p class="field-description">
                    ${localizeTerm(
                      this,
                      "merchelloPayments_showInCheckoutDescription",
                      "When checked, this payment method will be displayed as an option for customers during checkout. Uncheck to keep the provider installed but hidden from customers.",
                    )}
                  </p>
                </div>

                ${this._renderTestMode()}

                ${provider?.supportsVaultedPayments ? html`
                  <div class="form-field checkbox-field">
                    <uui-checkbox
                      id="isVaultingEnabled"
                      label=${localizeTerm(
                        this,
                        "merchelloPayments_enableVaulting",
                        "Enable Payment Method Vaulting",
                      )}
                      ?checked=${this._isVaultingEnabled}
                      @change=${(e: Event) =>
                        (this._isVaultingEnabled = (e.target as HTMLInputElement).checked)}
                    >
                      ${localizeTerm(
                        this,
                        "merchelloPayments_enableVaulting",
                        "Enable Payment Method Vaulting",
                      )}
                    </uui-checkbox>
                    <p class="field-description">
                      ${localizeTerm(
                        this,
                        "merchelloPayments_enableVaultingDescription",
                        "Allow customers to save payment methods for future purchases. Only available when the provider supports vaulting.",
                      )}
                    </p>
                  </div>
                ` : nothing}

                ${this._fields.length > 0
                  ? html`
                      <hr />
                      <h3>
                        ${localizeTerm(
                          this,
                          "merchelloPayments_providerConfiguration",
                          "Provider Configuration",
                        )}
                      </h3>
                      <merchello-provider-settings-source
                        .scope=${this.data?.setting}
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
            label=${saveLabel}
            look="primary"
            color="positive"
            @click=${this._handleSave}
            ?disabled=${this._isLoading || this._hasLoadFailed || this._isSaving}
          >
            ${this._isSaving ? html`<uui-loader-circle></uui-loader-circle>` : nothing}
            ${saveLabel}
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

export default MerchelloPaymentProviderConfigModalElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-payment-provider-config-modal": MerchelloPaymentProviderConfigModalElement;
  }
}

