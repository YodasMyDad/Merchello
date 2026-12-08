import {
  html,
  nothing,
  customElement,
  property,
  state,
} from "@umbraco-cms/backoffice/external/lit";
import { UmbLitElement } from "@umbraco-cms/backoffice/lit-element";
import { UmbFormControlMixin } from "@umbraco-cms/backoffice/validation";
import { UmbChangeEvent } from "@umbraco-cms/backoffice/event";
import type {
  UmbPropertyEditorConfigCollection,
  UmbPropertyEditorUiElement,
} from "@umbraco-cms/backoffice/property-editor";
import { MerchelloApi } from "@api/merchello-api.js";
import type { ActionDto } from "@shared/types/action.types.js";
import { automatePickerStyles } from "@automate/styles/automate-picker.styles.js";
import {
  buildSelectOptions,
  normalizePickerValue,
  readBooleanConfig,
  readStringConfig,
} from "@automate/utils/picker-options.js";

@customElement("merchello-automate-server-side-action-picker")
export class MerchelloAutomateServerSideActionPickerElement
  extends UmbFormControlMixin<string | undefined, typeof UmbLitElement, undefined>(
    UmbLitElement,
    undefined
  )
  implements UmbPropertyEditorUiElement
{
  @property({ type: Boolean, reflect: true })
  readonly = false;

  @state()
  private _actions: ActionDto[] = [];

  @state()
  private _isLoading = false;

  @state()
  private _errorMessage: string | null = null;

  @state()
  private _allowEmpty = false;

  @state()
  private _emptyLabel = "Select a Merchello server-side action...";

  #isConnected = false;

  public set config(config: UmbPropertyEditorConfigCollection | undefined) {
    this._allowEmpty = readBooleanConfig(config, "allowEmpty", false);
    this._emptyLabel = readStringConfig(
      config,
      "emptyLabel",
      "Select a Merchello server-side action..."
    );
  }

  override connectedCallback(): void {
    super.connectedCallback();
    this.#isConnected = true;
    void this.#loadActions();
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    this.#isConnected = false;
  }

  async #loadActions(): Promise<void> {
    this._isLoading = true;
    this._errorMessage = null;

    const { data, error } = await MerchelloApi.getServerSideActions();
    if (!this.#isConnected) {
      return;
    }

    this._isLoading = false;

    if (error) {
      this._errorMessage = error.message || "Unable to load Merchello server-side actions.";
      return;
    }

    this._actions = [...(data ?? [])].filter((a) => a.behavior === "serverSide");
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
          <span>Loading server-side actions...</span>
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
            label="Retry loading server-side actions"
            @click=${() => void this.#loadActions()}
          >
            Retry
          </uui-button>
        </div>
      `;
    }

    const items = this._actions.map((action) => ({
      value: action.key,
      name: `[${action.category}] ${action.displayName} (${action.key})`,
    }));

    const options = buildSelectOptions({
      items,
      currentValue: this.value,
      allowEmpty: this._allowEmpty,
      emptyLabel: this._emptyLabel,
      placeholderLabel: "Select a Merchello server-side action...",
    });

    const selectedAction = this._actions.find(
      (a) => a.key.toLowerCase() === normalizePickerValue(this.value).toLowerCase()
    );

    return html`
      <div class="picker-container">
        <uui-select
          label="Merchello server-side action"
          .options=${options}
          ?disabled=${this.readonly}
          @change=${this.#onSelectionChange}
        ></uui-select>
        ${selectedAction?.description
          ? html`<p class="picker-hint">${selectedAction.description}</p>`
          : nothing}
        ${this._actions.length === 0
          ? html`<p class="picker-hint">No server-side Merchello actions are registered in this site.</p>`
          : nothing}
      </div>
    `;
  }

  static override readonly styles = [automatePickerStyles];
}

export default MerchelloAutomateServerSideActionPickerElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-automate-server-side-action-picker": MerchelloAutomateServerSideActionPickerElement;
  }
}
