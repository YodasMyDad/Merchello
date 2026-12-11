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
import type { ExchangeRateProviderDto } from "@exchange-rate-providers/types/exchange-rate-providers.types.js";
import { automatePickerStyles } from "@automate/styles/automate-picker.styles.js";
import {
  buildSelectOptions,
  normalizePickerValue,
  readBooleanConfig,
  readStringConfig,
} from "@automate/utils/picker-options.js";

/**
 * Passive Umbraco Property Editor UI for picking a Merchello Exchange Rate Provider alias.
 */
@customElement("merchello-automate-exchange-rate-provider-picker")
export class MerchelloAutomateExchangeRateProviderPickerElement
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
  private _providers: ExchangeRateProviderDto[] = [];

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
    void this.#loadProviders();
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    this._isConnected = false;
  }

  async #loadProviders(): Promise<void> {
    this._isLoading = true;
    this._errorMessage = null;

    const { data, error } = await MerchelloApi.getExchangeRateProviders();
    if (!this._isConnected) {
      return;
    }

    this._isLoading = false;

    if (error) {
      this._errorMessage =
        error.message ||
        localizeTerm(
          this,
          "merchelloAutomate_unableToLoadExchangeRateProviders",
          "Unable to load exchange rate providers.",
        );
      return;
    }

    this._providers = [...(data ?? [])].sort((a, b) => {
      if (a.isActive !== b.isActive) return a.isActive ? -1 : 1;
      return a.displayName.localeCompare(b.displayName);
    });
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
          <span>${localizeTerm(this, "merchelloAutomate_loadingExchangeRateProviders", "Loading exchange rate providers...")}</span>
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
            label=${localizeTerm(this, "merchelloAutomate_retryLoadingExchangeRateProviders", "Retry loading exchange rate providers")}
            @click=${() => void this.#loadProviders()}
          >
            ${localizeTerm(this, "merchelloCommon_retry", "Retry")}
          </uui-button>
        </div>
      `;
    }

    const activeLabel = localizeTerm(this, "merchelloCommon_active", "Active");
    const items = this._providers.map((provider) => ({
      value: provider.alias,
      name: provider.isActive
        ? `${provider.displayName} (${provider.alias}) [${activeLabel}]`
        : `${provider.displayName} (${provider.alias})`,
    }));

    const options = buildSelectOptions({
      items,
      currentValue: this.value,
      allowEmpty: this._allowEmpty,
      emptyLabel:
        this._emptyLabel ||
        localizeTerm(this, "merchelloAutomate_anyExchangeRateProvider", "Any exchange rate provider"),
      placeholderLabel: localizeTerm(
        this,
        "merchelloAutomate_selectExchangeRateProvider",
        "Select an exchange rate provider...",
      ),
    });

    return html`
      <div class="picker-container">
        <uui-select
          label=${localizeTerm(this, "merchelloAutomate_exchangeRateProviderLabel", "Exchange rate provider")}
          .options=${options}
          ?disabled=${this.readonly}
          @change=${this.#onSelectionChange}
        ></uui-select>
        ${this._providers.length === 0
          ? html`<p class="picker-hint">${localizeTerm(
              this,
              "merchelloAutomate_noExchangeRateProviders",
              "No exchange rate providers available.",
            )}</p>`
          : nothing}
      </div>
    `;
  }

  static override readonly styles = [automatePickerStyles];
}

export default MerchelloAutomateExchangeRateProviderPickerElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-automate-exchange-rate-provider-picker": MerchelloAutomateExchangeRateProviderPickerElement;
  }
}
