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
import type { CustomerSegmentListItemDto } from "@customers/types/segment.types.js";
import { automatePickerStyles } from "@automate/styles/automate-picker.styles.js";
import {
  buildSelectOptions,
  normalizePickerValue,
  readBooleanConfig,
  readStringConfig,
} from "@automate/utils/picker-options.js";

@customElement("merchello-automate-customer-segment-picker")
export class MerchelloAutomateCustomerSegmentPickerElement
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
  private _segments: CustomerSegmentListItemDto[] = [];

  @state()
  private _isLoading = false;

  @state()
  private _errorMessage: string | null = null;

  @state()
  private _allowEmpty = false;

  @state()
  private _emptyLabel = "";

  @state()
  private _manualOnly = false;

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
    this._manualOnly = readBooleanConfig(config, "manualOnly", false);
  }

  override connectedCallback(): void {
    super.connectedCallback();
    this._isConnected = true;
    void this.#loadSegments();
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    this._isConnected = false;
  }

  async #loadSegments(): Promise<void> {
    this._isLoading = true;
    this._errorMessage = null;

    const { data, error } = await MerchelloApi.getCustomerSegments();
    if (!this._isConnected) {
      return;
    }

    this._isLoading = false;

    if (error) {
      this._errorMessage =
        error.message ||
        localizeTerm(
          this,
          "merchelloAutomate_unableToLoadCustomerSegments",
          "Unable to load Merchello customer segments.",
        );
      return;
    }

    this._segments = [...(data ?? [])].sort((a, b) => a.name.localeCompare(b.name));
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
          <span>${localizeTerm(this, "merchelloAutomate_loadingCustomerSegments", "Loading customer segments...")}</span>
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
            label=${localizeTerm(this, "merchelloAutomate_retryLoadingCustomerSegments", "Retry loading customer segments")}
            @click=${() => void this.#loadSegments()}
          >
            ${localizeTerm(this, "merchelloCommon_retry", "Retry")}
          </uui-button>
        </div>
      `;
    }

    const visibleSegments = this._manualOnly
      ? this._segments.filter((s) => s.segmentType === "Manual")
      : this._segments;

    const inactiveBadge = localizeTerm(this, "merchelloAutomate_inactiveTag", "[Inactive]");
    const items = visibleSegments.map((segment) => {
      const inactiveTag = segment.isActive ? "" : ` ${inactiveBadge}`;
      return {
        value: segment.id,
        name: `${segment.name} (${segment.segmentType})${inactiveTag}`,
      };
    });

    const options = buildSelectOptions({
      items,
      currentValue: this.value,
      allowEmpty: this._allowEmpty,
      emptyLabel:
        this._emptyLabel ||
        localizeTerm(this, "merchelloAutomate_anyCustomerSegment", "Any customer segment"),
      placeholderLabel: this._manualOnly
        ? localizeTerm(
            this,
            "merchelloAutomate_selectManualCustomerSegment",
            "Select a manual customer segment...",
          )
        : localizeTerm(
            this,
            "merchelloAutomate_selectCustomerSegment",
            "Select a customer segment...",
          ),
    });

    return html`
      <div class="picker-container">
        <uui-select
          label=${localizeTerm(this, "merchelloAutomate_customerSegmentLabel", "Merchello customer segment")}
          .options=${options}
          ?disabled=${this.readonly}
          @change=${this.#onSelectionChange}
        ></uui-select>
        ${visibleSegments.length === 0
          ? html`
              <p class="picker-hint">
                ${this._manualOnly
                  ? localizeTerm(
                      this,
                      "merchelloAutomate_noManualCustomerSegments",
                      "No manual customer segments configured yet.",
                    )
                  : localizeTerm(
                      this,
                      "merchelloAutomate_noCustomerSegments",
                      "No customer segments configured yet.",
                    )}
              </p>
            `
          : nothing}
      </div>
    `;
  }

  static override readonly styles = [automatePickerStyles];
}

export default MerchelloAutomateCustomerSegmentPickerElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-automate-customer-segment-picker": MerchelloAutomateCustomerSegmentPickerElement;
  }
}
