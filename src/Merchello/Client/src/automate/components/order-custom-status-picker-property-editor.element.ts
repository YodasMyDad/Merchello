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
import type { CustomOrderStatusDto } from "@orders/types/order.types.js";
import { automatePickerStyles } from "@automate/styles/automate-picker.styles.js";
import {
  buildSelectOptions,
  normalizePickerValue,
  readBooleanConfig,
  readStringConfig,
} from "@automate/utils/picker-options.js";

/**
 * Passive Umbraco Property Editor UI for picking a Merchello Custom Order Sub-Status.
 * Stores portable custom status aliases (while preserving saved GUIDs/bindings).
 */
@customElement("merchello-automate-order-custom-status-picker")
export class MerchelloAutomateOrderCustomStatusPickerElement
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
  private _statuses: CustomOrderStatusDto[] = [];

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
    void this.#loadStatuses();
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    this._isConnected = false;
  }

  async #loadStatuses(): Promise<void> {
    this._isLoading = true;
    this._errorMessage = null;

    const { data, error } = await MerchelloApi.getCustomOrderStatuses();
    if (!this._isConnected) {
      return;
    }

    this._isLoading = false;

    if (error) {
      this._errorMessage =
        error.message ||
        localizeTerm(
          this,
          "merchelloAutomate_unableToLoadCustomStatuses",
          "Unable to load custom order statuses.",
        );
      return;
    }

    this._statuses = [...(data ?? [])].sort((a, b) => a.sortOrder - b.sortOrder || a.name.localeCompare(b.name));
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
          <span>${localizeTerm(this, "merchelloAutomate_loadingCustomStatuses", "Loading custom statuses...")}</span>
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
            label=${localizeTerm(this, "merchelloAutomate_retryLoadingCustomStatuses", "Retry loading custom statuses")}
            @click=${() => void this.#loadStatuses()}
          >
            ${localizeTerm(this, "merchelloCommon_retry", "Retry")}
          </uui-button>
        </div>
      `;
    }

    const inactiveSuffix = localizeTerm(this, "merchelloCommon_inactive", "Inactive");
    const items = this._statuses.map((status) => {
      const stateSuffix = status.isActive ? "" : ` [${inactiveSuffix}]`;
      return {
        value: status.alias,
        name: `${status.name} (${status.alias}) · ${status.mappedOrderStatusLabel}${stateSuffix}`,
      };
    });

    // If a legacy GUID was stored, match it to the status alias for display when available
    const normalizedCurrent = normalizePickerValue(this.value);
    const matchedById = this._statuses.find(
      (s) => s.id.toLowerCase() === normalizedCurrent.toLowerCase(),
    );
    const effectiveValue = matchedById ? matchedById.alias : this.value;

    const options = buildSelectOptions({
      items,
      currentValue: effectiveValue,
      allowEmpty: this._allowEmpty,
      emptyLabel: this._emptyLabel || localizeTerm(this, "merchelloAutomate_anyCustomStatus", "Any custom status"),
      placeholderLabel: localizeTerm(this, "merchelloAutomate_selectCustomStatus", "Select a custom status..."),
    });

    return html`
      <div class="picker-container">
        <uui-select
          label=${localizeTerm(this, "merchelloAutomate_customStatusLabel", "Custom order status")}
          .options=${options}
          ?disabled=${this.readonly}
          @change=${this.#onSelectionChange}
        ></uui-select>
        ${this._statuses.length === 0
          ? html`<p class="picker-hint">${localizeTerm(
              this,
              "merchelloAutomate_noCustomStatuses",
              "No custom order statuses configured yet.",
            )}</p>`
          : nothing}
      </div>
    `;
  }

  static override readonly styles = [automatePickerStyles];
}

export default MerchelloAutomateOrderCustomStatusPickerElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-automate-order-custom-status-picker": MerchelloAutomateOrderCustomStatusPickerElement;
  }
}
