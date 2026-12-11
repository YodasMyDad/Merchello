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
import { UMB_MODAL_MANAGER_CONTEXT } from "@umbraco-cms/backoffice/modal";
import type {
  UmbPropertyEditorConfigCollection,
  UmbPropertyEditorUiElement,
} from "@umbraco-cms/backoffice/property-editor";
import { MERCHELLO_CUSTOMER_PICKER_MODAL } from "@customers/modals/customer-picker-modal.token.js";
import { MerchelloApi } from "@api/merchello-api.js";
import { localizeTerm } from "@localization/utils/localize.js";
import { automatePickerStyles } from "@automate/styles/automate-picker.styles.js";
import { isDynamicBindingValue, normalizePickerValue } from "@automate/utils/picker-options.js";

interface ResolvedCustomer {
  id: string;
  name: string;
  subtitle: string;
  notFound: boolean;
}

/**
 * Passive Umbraco Property Editor UI for picking a Merchello Customer via searchable sidebar modal.
 */
@customElement("merchello-automate-customer-picker")
export class MerchelloAutomateCustomerPickerElement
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

  public config?: UmbPropertyEditorConfigCollection;

  @state()
  private _selected: ResolvedCustomer | null = null;

  @state()
  private _isLoading = false;

  #modalManager?: typeof UMB_MODAL_MANAGER_CONTEXT.TYPE;
  private _isConnected = false;
  private _requestId = 0;

  constructor() {
    super();
    this.addValidator(
      "valueMissing",
      () => this.mandatoryMessage,
      () => !this.readonly && Boolean(this.mandatory) && normalizePickerValue(this.value).length === 0,
    );
    this.consumeContext(UMB_MODAL_MANAGER_CONTEXT, (ctx) => {
      this.#modalManager = ctx;
    });
  }

  public override set value(val: string | undefined) {
    super.value = val;
    if (this._isConnected) {
      void this.#resolveValue(val);
    } else if (!normalizePickerValue(val)) {
      this._selected = null;
      this._isLoading = false;
    }
  }

  public override get value(): string | undefined {
    return super.value;
  }

  override connectedCallback(): void {
    super.connectedCallback();
    this._isConnected = true;
    if (normalizePickerValue(this.value)) {
      void this.#resolveValue(this.value);
    }
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    this._isConnected = false;
  }

  async #resolveValue(val: string | undefined): Promise<void> {
    const requestId = ++this._requestId;
    const normalized = normalizePickerValue(val);

    if (!normalized) {
      this._selected = null;
      this._isLoading = false;
      return;
    }

    if (isDynamicBindingValue(normalized)) {
      this._selected = {
        id: normalized,
        name: normalized,
        subtitle: localizeTerm(this, "merchelloAutomate_dynamicBindingValue", "Dynamic binding expression"),
        notFound: false,
      };
      this._isLoading = false;
      return;
    }

    this._isLoading = true;
    const { data, error } = await MerchelloApi.getCustomer(normalized);
    if (!this._isConnected || requestId !== this._requestId) {
      return;
    }

    this._isLoading = false;

    if (error || !data) {
      this._selected = {
        id: normalized,
        name: localizeTerm(this, "merchelloAutomate_customerNotFound", "Customer not found"),
        subtitle: normalized,
        notFound: true,
      };
      return;
    }

    const fullName = [data.firstName, data.lastName].filter(Boolean).join(" ").trim();
    const displayName = fullName || data.email;
    const subtitleParts = [fullName ? data.email : null].filter(Boolean) as string[];
    if (typeof data.orderCount === "number") {
      subtitleParts.push(
        localizeTerm(this, "merchelloAutomate_orderCountSummary", "%0% orders", data.orderCount),
      );
    }

    this._selected = {
      id: data.id,
      name: displayName,
      subtitle: subtitleParts.join(" · ") || data.id,
      notFound: false,
    };
  }

  async #openPicker(): Promise<void> {
    if (this.readonly || !this.#modalManager) {
      return;
    }

    const result = await this.#modalManager
      .open(this, MERCHELLO_CUSTOMER_PICKER_MODAL, {
        data: {
          multiSelect: false,
        },
      })
      .onSubmit()
      .catch(() => undefined);

    if (!this._isConnected || !result || result.selectedCustomerIds.length === 0) {
      return;
    }

    const customerId = result.selectedCustomerIds[0];
    super.value = customerId;
    this.dispatchEvent(new UmbChangeEvent());
    void this.#resolveValue(customerId);
  }

  #clearSelection(): void {
    if (this.readonly) {
      return;
    }

    this._selected = null;
    super.value = undefined;
    this.dispatchEvent(new UmbChangeEvent());
  }

  override render() {
    if (this._isLoading) {
      return html`
        <div class="picker-loading" role="status" aria-live="polite">
          <uui-loader-circle></uui-loader-circle>
          <span>${localizeTerm(this, "merchelloAutomate_loadingCustomer", "Loading customer...")}</span>
        </div>
      `;
    }

    if (this._selected) {
      return html`
        <div class="picker-container">
          <div class="entity-card ${this._selected.notFound ? "entity-card--warning" : ""}">
            <div class="entity-card__icon">
              <uui-icon name=${this._selected.notFound ? "icon-alert" : "icon-user"}></uui-icon>
            </div>
            <div class="entity-card__body">
              <span class="entity-card__title">${this._selected.name}</span>
              <span class="entity-card__subtitle">${this._selected.subtitle}</span>
            </div>
            ${!this.readonly
              ? html`
                  <div class="entity-card__actions">
                    <uui-button
                      compact
                      look="secondary"
                      label=${localizeTerm(this, "merchelloAutomate_changeCustomer", "Change customer")}
                      @click=${() => void this.#openPicker()}
                    >
                      ${localizeTerm(this, "merchelloAutomate_change", "Change")}
                    </uui-button>
                    <uui-button
                      compact
                      look="secondary"
                      color="danger"
                      label=${localizeTerm(this, "merchelloAutomate_clearCustomer", "Clear customer")}
                      @click=${this.#clearSelection}
                    >
                      <uui-icon name="icon-trash"></uui-icon>
                    </uui-button>
                  </div>
                `
              : nothing}
          </div>
        </div>
      `;
    }

    return html`
      <div class="picker-container">
        <uui-button
          class="picker-add-button"
          look="placeholder"
          ?disabled=${this.readonly}
          label=${localizeTerm(this, "merchelloAutomate_chooseCustomer", "Choose customer")}
          @click=${() => void this.#openPicker()}
        >
          <uui-icon name="icon-user"></uui-icon>
          ${localizeTerm(this, "merchelloAutomate_chooseCustomer", "Choose customer")}
        </uui-button>
      </div>
    `;
  }

  static override readonly styles = [automatePickerStyles];
}

export default MerchelloAutomateCustomerPickerElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-automate-customer-picker": MerchelloAutomateCustomerPickerElement;
  }
}
