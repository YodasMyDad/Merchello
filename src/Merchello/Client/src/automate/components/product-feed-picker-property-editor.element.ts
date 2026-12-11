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
import type { ProductFeedListItemDto } from "@product-feed/types/product-feed.types.js";
import { automatePickerStyles } from "@automate/styles/automate-picker.styles.js";
import {
  buildSelectOptions,
  normalizePickerValue,
  readBooleanConfig,
  readStringConfig,
} from "@automate/utils/picker-options.js";

@customElement("merchello-automate-product-feed-picker")
export class MerchelloAutomateProductFeedPickerElement
  extends UmbFormControlMixin<string | undefined, typeof UmbLitElement, undefined>(
    UmbLitElement,
    undefined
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
  private _feeds: ProductFeedListItemDto[] = [];

  @state()
  private _isLoading = false;

  @state()
  private _errorMessage: string | null = null;

  @state()
  private _allowEmpty = false;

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
    this._allowEmpty = readBooleanConfig(config, "allowEmpty", false);
    this._emptyLabel = readStringConfig(config, "emptyLabel", "");
  }

  override connectedCallback(): void {
    super.connectedCallback();
    this._isConnected = true;
    void this.#loadFeeds();
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    this._isConnected = false;
  }

  async #loadFeeds(): Promise<void> {
    this._isLoading = true;
    this._errorMessage = null;

    const { data, error } = await MerchelloApi.getProductFeeds();
    if (!this._isConnected) {
      return;
    }

    this._isLoading = false;

    if (error) {
      this._errorMessage =
        error.message ||
        localizeTerm(
          this,
          "merchelloAutomate_unableToLoadProductFeeds",
          "Unable to load Merchello product feeds.",
        );
      return;
    }

    this._feeds = [...(data ?? [])].sort((a, b) => a.name.localeCompare(b.name));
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
          <span>${localizeTerm(this, "merchelloAutomate_loadingProductFeeds", "Loading product feeds...")}</span>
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
            label=${localizeTerm(this, "merchelloAutomate_retryLoadingProductFeeds", "Retry loading product feeds")}
            @click=${() => void this.#loadFeeds()}
          >
            ${localizeTerm(this, "merchelloCommon_retry", "Retry")}
          </uui-button>
        </div>
      `;
    }

    const disabledBadge = localizeTerm(this, "merchelloAutomate_disabledTag", "[Disabled]");
    const items = this._feeds.map((feed) => {
      const status = feed.isEnabled ? "" : ` ${disabledBadge}`;
      const channel = feed.channelLabel ? ` — ${feed.channelLabel}` : "";
      return {
        value: feed.id,
        name: `${feed.name}${channel}${status}`,
      };
    });

    const options = buildSelectOptions({
      items,
      currentValue: this.value,
      allowEmpty: this._allowEmpty,
      emptyLabel:
        this._emptyLabel ||
        localizeTerm(this, "merchelloAutomate_anyProductFeed", "Any product feed"),
      placeholderLabel: localizeTerm(this, "merchelloAutomate_selectProductFeed", "Select a product feed..."),
    });

    return html`
      <div class="picker-container">
        <uui-select
          label=${localizeTerm(this, "merchelloAutomate_productFeedLabel", "Merchello product feed")}
          .options=${options}
          ?disabled=${this.readonly}
          @change=${this.#onSelectionChange}
        ></uui-select>
        ${this._feeds.length === 0
          ? html`<p class="picker-hint">${localizeTerm(
              this,
              "merchelloAutomate_noProductFeeds",
              "No Merchello product feeds configured yet.",
            )}</p>`
          : nothing}
      </div>
    `;
  }

  static override readonly styles = [automatePickerStyles];
}

export default MerchelloAutomateProductFeedPickerElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-automate-product-feed-picker": MerchelloAutomateProductFeedPickerElement;
  }
}
