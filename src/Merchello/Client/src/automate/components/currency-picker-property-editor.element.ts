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
import type { CurrencyDto } from "@setup/types/setup.types.js";
import { automatePickerStyles } from "@automate/styles/automate-picker.styles.js";
import {
  buildSelectOptions,
  normalizePickerValue,
  readBooleanConfig,
  readStringConfig,
} from "@automate/utils/picker-options.js";

/**
 * Passive Umbraco Property Editor UI for picking an ISO 4217 currency code.
 * Stores portable 3-letter uppercase currency codes (e.g. GBP, USD, EUR).
 */
@customElement("merchello-automate-currency-picker")
export class MerchelloAutomateCurrencyPickerElement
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
  private _currencies: CurrencyDto[] = [];

  @state()
  private _isLoading = false;

  @state()
  private _errorMessage: string | null = null;

  @state()
  private _allowEmpty = true;

  @state()
  private _emptyLabel = "";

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
    this._emptyLabel = readStringConfig(config, "emptyLabel", "");
  }

  override connectedCallback(): void {
    super.connectedCallback();
    this._isConnected = true;
    void this.#loadCurrencies();
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    this._isConnected = false;
  }

  async #loadCurrencies(): Promise<void> {
    this._isLoading = true;
    this._errorMessage = null;

    const { data, error } = await MerchelloApi.getCurrencies();
    if (!this._isConnected) {
      return;
    }

    this._isLoading = false;

    if (error) {
      this._errorMessage =
        error.message ||
        localizeTerm(this, "merchelloAutomate_unableToLoadCurrencies", "Unable to load currencies.");
      return;
    }

    this._currencies = [...(data ?? [])].sort((a, b) => a.code.localeCompare(b.code));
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

  override render() {
    if (this._isLoading) {
      return html`
        <div class="picker-loading" role="status" aria-live="polite">
          <uui-loader-circle></uui-loader-circle>
          <span>${localizeTerm(this, "merchelloAutomate_loadingCurrencies", "Loading currencies...")}</span>
        </div>
      `;
    }

    if (this._errorMessage) {
      return html`
        <div class="picker-error" role="alert">
          <span>${this._errorMessage}</span>
          <uui-button
            compact
            look="secondary"
            label=${localizeTerm(this, "merchelloAutomate_retryLoadingCurrencies", "Retry loading currencies")}
            @click=${() => void this.#loadCurrencies()}
          >
            ${localizeTerm(this, "merchelloCommon_retry", "Retry")}
          </uui-button>
        </div>
      `;
    }

    const items = this._currencies.map((currency) => ({
      value: currency.code,
      name: `${currency.code} — ${currency.name} (${currency.symbol})`,
    }));

    const options = buildSelectOptions({
      items,
      currentValue: this.value,
      allowEmpty: this._allowEmpty,
      emptyLabel: this._emptyLabel || localizeTerm(this, "merchelloAutomate_anyCurrency", "Any currency"),
      placeholderLabel: localizeTerm(this, "merchelloAutomate_selectCurrency", "Select a currency..."),
    });

    return html`
      <div class="picker-container">
        <uui-select
          label=${localizeTerm(this, "merchelloAutomate_currencyLabel", "Currency")}
          .options=${options}
          ?disabled=${this.readonly}
          @change=${this.#onSelectionChange}
        ></uui-select>
        ${this._currencies.length === 0
          ? html`<p class="picker-hint">${localizeTerm(
              this,
              "merchelloAutomate_noCurrencies",
              "No currencies available.",
            )}</p>`
          : nothing}
      </div>
    `;
  }

  static override readonly styles = [automatePickerStyles];
}

export default MerchelloAutomateCurrencyPickerElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-automate-currency-picker": MerchelloAutomateCurrencyPickerElement;
  }
}
