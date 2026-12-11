import {
  html,
  nothing,
  customElement,
  property,
  state,
} from "@umbraco-cms/backoffice/external/lit";
import { UmbLitElement } from "@umbraco-cms/backoffice/lit-element";
import {
  UMB_VALIDATION_EMPTY_LOCALIZATION_KEY,
  UmbFormControlMixin,
} from "@umbraco-cms/backoffice/validation";
import { UmbChangeEvent } from "@umbraco-cms/backoffice/event";
import type {
  UmbPropertyEditorConfigCollection,
  UmbPropertyEditorUiElement,
} from "@umbraco-cms/backoffice/property-editor";
import { MerchelloApi } from "@api/merchello-api.js";
import { localizeTerm } from "@localization/utils/localize.js";
import { automatePickerStyles } from "@automate/styles/automate-picker.styles.js";
import {
  buildSelectOptions,
  normalizePickerValue,
  readBooleanConfig,
  readStringConfig,
} from "@automate/utils/picker-options.js";

/**
 * Passive Umbraco Property Editor UI for picking an existing customer tag or entering a new one.
 */
@customElement("merchello-automate-customer-tag-picker")
export class MerchelloAutomateCustomerTagPickerElement
  extends UmbFormControlMixin<string | undefined, typeof UmbLitElement, undefined>(
    UmbLitElement,
    undefined,
  )
  implements UmbPropertyEditorUiElement
{
  @property({ type: Boolean, reflect: true })
  readonly = false;

  @property({ type: Boolean })
  mandatory = false;

  @property({ type: String })
  mandatoryMessage = UMB_VALIDATION_EMPTY_LOCALIZATION_KEY;

  @property({ type: String })
  name?: string;

  @state()
  private _tags: string[] = [];

  @state()
  private _isLoading = false;

  @state()
  private _errorMessage: string | null = null;

  @state()
  private _allowEmpty = true;

  @state()
  private _allowCustom = true;

  @state()
  private _emptyLabel = "";

  @state()
  private _useCustomInput = false;

  private _isConnected = false;

  constructor() {
    super();
    this.addValidator(
      "valueMissing",
      () => this.mandatoryMessage,
      () => !this.readonly && Boolean(this.mandatory) && normalizePickerValue(this.value).length === 0,
    );
  }

  public set config(config: UmbPropertyEditorConfigCollection | undefined) {
    this._allowEmpty = readBooleanConfig(config, "allowEmpty", true);
    this._allowCustom = readBooleanConfig(config, "allowCustom", true);
    this._emptyLabel = readStringConfig(config, "emptyLabel", "");
  }

  override connectedCallback(): void {
    super.connectedCallback();
    this._isConnected = true;
    void this.#loadTags();
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    this._isConnected = false;
  }

  async #loadTags(): Promise<void> {
    this._isLoading = true;
    this._errorMessage = null;

    const { data, error } = await MerchelloApi.getAllCustomerTags();
    if (!this._isConnected) {
      return;
    }

    this._isLoading = false;

    if (error) {
      this._errorMessage =
        error.message ||
        localizeTerm(this, "merchelloAutomate_unableToLoadCustomerTags", "Unable to load customer tags.");
      return;
    }

    this._tags = [...new Set((data ?? []).map((t) => t.trim()).filter(Boolean))].sort((a, b) =>
      a.localeCompare(b),
    );

    // If no existing tags exist yet and custom entry is allowed, default to text input
    const current = normalizePickerValue(this.value);
    if (
      this._allowCustom &&
      (this._tags.length === 0 ||
        (current.length > 0 && !this._tags.some((t) => t.toLowerCase() === current.toLowerCase())))
    ) {
      this._useCustomInput = true;
    }
  }

  #onSelectionChange(event: Event): void {
    if (this.readonly) {
      return;
    }

    const select = event.target as HTMLSelectElement;
    const nextValue = normalizePickerValue(select.value);
    this.value = nextValue.length > 0 ? nextValue : undefined;
    this.dispatchEvent(new UmbChangeEvent());
  }

  #onCustomInput(event: Event): void {
    if (this.readonly) {
      return;
    }

    const input = event.target as HTMLInputElement;
    const nextValue = normalizePickerValue(input.value);
    this.value = nextValue.length > 0 ? nextValue : undefined;
    this.dispatchEvent(new UmbChangeEvent());
  }

  #toggleMode(): void {
    this._useCustomInput = !this._useCustomInput;
  }

  override render() {
    if (this._isLoading) {
      return html`
        <div class="picker-loading" role="status" aria-live="polite">
          <uui-loader-circle></uui-loader-circle>
          <span>${localizeTerm(this, "merchelloAutomate_loadingCustomerTags", "Loading customer tags...")}</span>
        </div>
      `;
    }

    if (this._errorMessage && !this._allowCustom) {
      return html`
        <div class="picker-error" role="alert">
          <span>${this._errorMessage}</span>
          <uui-button
            compact
            look="secondary"
            label=${localizeTerm(this, "merchelloAutomate_retryLoadingCustomerTags", "Retry loading customer tags")}
            @click=${() => void this.#loadTags()}
          >
            ${localizeTerm(this, "merchelloCommon_retry", "Retry")}
          </uui-button>
        </div>
      `;
    }

    const showCustom = this._useCustomInput || (this._allowCustom && this._tags.length === 0);

    if (showCustom) {
      return html`
        <div class="tag-combobox">
          <div class="tag-combobox__row">
            <uui-input
              label=${localizeTerm(this, "merchelloAutomate_customerTagLabel", "Customer tag")}
              placeholder=${localizeTerm(this, "merchelloAutomate_enterCustomerTag", "Enter a customer tag...")}
              .value=${this.value ?? ""}
              ?readonly=${this.readonly}
              @input=${this.#onCustomInput}
            ></uui-input>
            ${this._tags.length > 0 && !this.readonly
              ? html`
                  <uui-button
                    compact
                    look="secondary"
                    label=${localizeTerm(this, "merchelloAutomate_chooseExistingTag", "Choose existing")}
                    @click=${this.#toggleMode}
                  >
                    ${localizeTerm(this, "merchelloAutomate_chooseExistingTag", "Choose existing")}
                  </uui-button>
                `
              : nothing}
          </div>
          ${this._errorMessage
            ? html`<p class="picker-hint">${this._errorMessage}</p>`
            : nothing}
        </div>
      `;
    }

    const options = buildSelectOptions({
      items: this._tags.map((tag) => ({ value: tag, name: tag })),
      currentValue: this.value,
      allowEmpty: this._allowEmpty,
      emptyLabel: this._emptyLabel || localizeTerm(this, "merchelloAutomate_anyTag", "Any tag"),
      placeholderLabel: localizeTerm(this, "merchelloAutomate_selectCustomerTag", "Select a customer tag..."),
    });

    return html`
      <div class="tag-combobox">
        <div class="tag-combobox__row">
          <uui-select
            label=${localizeTerm(this, "merchelloAutomate_customerTagLabel", "Customer tag")}
            .options=${options}
            ?disabled=${this.readonly}
            @change=${this.#onSelectionChange}
          ></uui-select>
          ${this._allowCustom && !this.readonly
            ? html`
                <uui-button
                  compact
                  look="secondary"
                  label=${localizeTerm(this, "merchelloAutomate_enterCustomTag", "New tag")}
                  @click=${this.#toggleMode}
                >
                  ${localizeTerm(this, "merchelloAutomate_enterCustomTag", "New tag")}
                </uui-button>
              `
            : nothing}
        </div>
      </div>
    `;
  }

  static override readonly styles = [automatePickerStyles];
}

export default MerchelloAutomateCustomerTagPickerElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-automate-customer-tag-picker": MerchelloAutomateCustomerTagPickerElement;
  }
}
