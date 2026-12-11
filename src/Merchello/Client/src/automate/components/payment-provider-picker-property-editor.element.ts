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
  type AutomatePickerItem,
} from "@automate/utils/picker-options.js";

/**
 * Passive Umbraco Property Editor UI for picking a Merchello Payment Provider alias.
 * Supports `paymentLinksOnly: true` for payment-link actions.
 */
@customElement("merchello-automate-payment-provider-picker")
export class MerchelloAutomatePaymentProviderPickerElement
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
  private _items: AutomatePickerItem[] = [];

  @state()
  private _isLoading = false;

  @state()
  private _errorMessage: string | null = null;

  @state()
  private _allowEmpty = true;

  @state()
  private _emptyLabel = "";

  @state()
  private _paymentLinksOnly = false;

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
    const nextPaymentLinksOnly = readBooleanConfig(config, "paymentLinksOnly", false);
    const changed = nextPaymentLinksOnly !== this._paymentLinksOnly;
    this._paymentLinksOnly = nextPaymentLinksOnly;
    if (changed && this._isConnected) {
      void this.#loadProviders();
    }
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

    if (this._paymentLinksOnly) {
      const { data, error } = await MerchelloApi.getPaymentLinkProviders();
      if (!this._isConnected) {
        return;
      }

      this._isLoading = false;
      if (error) {
        this._errorMessage =
          error.message ||
          localizeTerm(
            this,
            "merchelloAutomate_unableToLoadPaymentProviders",
            "Unable to load payment providers.",
          );
        return;
      }

      this._items = [...(data ?? [])]
        .sort((a, b) => a.displayName.localeCompare(b.displayName))
        .map((provider) => ({
          value: provider.alias,
          name: `${provider.displayName} (${provider.alias})`,
        }));
      return;
    }

    const [configuredRes, availableRes] = await Promise.all([
      MerchelloApi.getPaymentProviders(),
      MerchelloApi.getAvailablePaymentProviders(),
    ]);

    if (!this._isConnected) {
      return;
    }

    this._isLoading = false;

    if (configuredRes.error && availableRes.error) {
      this._errorMessage =
        configuredRes.error.message ||
        availableRes.error.message ||
        localizeTerm(
          this,
          "merchelloAutomate_unableToLoadPaymentProviders",
          "Unable to load payment providers.",
        );
      return;
    }

    const disabledLabel = localizeTerm(this, "merchelloCommon_disabled", "Disabled");
    const byAlias = new Map<string, { value: string; name: string; enabled: boolean }>();

    for (const setting of configuredRes.data ?? []) {
      const key = setting.providerAlias.toLowerCase();
      if (!byAlias.has(key)) {
        const suffix = setting.isEnabled ? "" : ` [${disabledLabel}]`;
        byAlias.set(key, {
          value: setting.providerAlias,
          name: `${setting.displayName} (${setting.providerAlias})${suffix}`,
          enabled: setting.isEnabled,
        });
      }
    }

    for (const provider of availableRes.data ?? []) {
      const key = provider.alias.toLowerCase();
      if (!byAlias.has(key)) {
        byAlias.set(key, {
          value: provider.alias,
          name: `${provider.displayName} (${provider.alias})`,
          enabled: provider.isEnabled,
        });
      }
    }

    this._items = [...byAlias.values()]
      .sort((a, b) => {
        if (a.enabled !== b.enabled) return a.enabled ? -1 : 1;
        return a.name.localeCompare(b.name);
      })
      .map(({ value, name }) => ({ value, name }));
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
          <span>${localizeTerm(this, "merchelloAutomate_loadingPaymentProviders", "Loading payment providers...")}</span>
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
            label=${localizeTerm(this, "merchelloAutomate_retryLoadingPaymentProviders", "Retry loading payment providers")}
            @click=${() => void this.#loadProviders()}
          >
            ${localizeTerm(this, "merchelloCommon_retry", "Retry")}
          </uui-button>
        </div>
      `;
    }

    const options = buildSelectOptions({
      items: this._items,
      currentValue: this.value,
      allowEmpty: this._allowEmpty,
      emptyLabel:
        this._emptyLabel ||
        localizeTerm(this, "merchelloAutomate_anyPaymentProvider", "Any payment provider"),
      placeholderLabel: localizeTerm(
        this,
        "merchelloAutomate_selectPaymentProvider",
        "Select a payment provider...",
      ),
    });

    return html`
      <div class="picker-container">
        <uui-select
          label=${localizeTerm(this, "merchelloAutomate_paymentProviderLabel", "Payment provider")}
          .options=${options}
          ?disabled=${this.readonly}
          @change=${this.#onSelectionChange}
        ></uui-select>
        ${this._items.length === 0
          ? html`<p class="picker-hint">${localizeTerm(
              this,
              "merchelloAutomate_noPaymentProviders",
              "No payment providers available.",
            )}</p>`
          : nothing}
      </div>
    `;
  }

  static override readonly styles = [automatePickerStyles];
}

export default MerchelloAutomatePaymentProviderPickerElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-automate-payment-provider-picker": MerchelloAutomatePaymentProviderPickerElement;
  }
}
