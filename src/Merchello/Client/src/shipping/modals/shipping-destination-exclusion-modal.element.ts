import { html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbModalBaseElement } from "@umbraco-cms/backoffice/modal";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import { MerchelloApi } from "@api/merchello-api.js";
import { modalLayoutStyles } from "@shared/styles/modal-layout.styles.js";
import type {
  ShippingDestinationExclusionModalData,
  ShippingDestinationExclusionModalValue,
} from "@shipping/modals/shipping-destination-exclusion-modal.token.js";
import "@shared/components/load-error.element.js";
import { localizeTerm } from "@localization/utils/localize.js";

interface CountryOption {
  code: string;
  name: string;
}

interface RegionOption {
  regionCode: string;
  name: string;
}

@customElement("merchello-shipping-destination-exclusion-modal")
export class MerchelloShippingDestinationExclusionModalElement extends UmbModalBaseElement<
  ShippingDestinationExclusionModalData,
  ShippingDestinationExclusionModalValue
> {
  @state() private _isSaving = false;
  @state() private _isLoadingCountries = true;
  @state() private _countriesLoadError: string | null = null;
  @state() private _regionsLoadError: string | null = null;
  @state() private _isLoadingRegions = false;
  @state() private _countryCode = "";
  @state() private _regionCode = "";
  @state() private _countries: CountryOption[] = [];
  @state() private _regions: RegionOption[] = [];

  #notificationContext?: UmbNotificationContext;

  constructor() {
    super();
    this.consumeContext(UMB_NOTIFICATION_CONTEXT, (context) => {
      this.#notificationContext = context;
    });
  }

  override connectedCallback(): void {
    super.connectedCallback();
    this._loadCountries();

    if (this.data?.exclusion) {
      this._countryCode = this.data.exclusion.countryCode;
      this._regionCode = this.data.exclusion.regionCode ?? "";

      if (this._countryCode) {
        this._loadRegions(this._countryCode);
      }
    }
  }

  private async _loadCountries(): Promise<void> {
    this._isLoadingCountries = true;

    if (this.data?.warehouseId) {
      const { data, error } = await MerchelloApi.getAvailableDestinationsForWarehouse(this.data.warehouseId);
      this._countriesLoadError = error?.message ?? null;
      if (data) {
        this._countries = data;
      }
    } else {
      const { data, error } = await MerchelloApi.getCountries();
      this._countriesLoadError = error?.message ?? null;
      if (data) {
        this._countries = data;
      }
    }

    this._isLoadingCountries = false;
  }

  private async _loadRegions(countryCode: string): Promise<void> {
    this._isLoadingRegions = true;
    this._regions = [];
    this._regionsLoadError = null;

    if (this.data?.warehouseId) {
      const { data, error } = await MerchelloApi.getAvailableRegionsForWarehouse(this.data.warehouseId, countryCode);
      this._regionsLoadError = error?.message ?? null;
      if (data) {
        this._regions = data;
      }
    } else {
      const { data, error } = await MerchelloApi.getLocalityRegions(countryCode);
      this._regionsLoadError = error?.message ?? null;
      if (data) {
        this._regions = data;
      }
    }

    this._isLoadingRegions = false;
  }

  private _handleCountryChange(e: Event): void {
    const value = (e.target as HTMLSelectElement).value;
    this._countryCode = value;
    this._regionCode = "";
    this._regions = [];
    this._regionsLoadError = null;

    if (value) {
      this._loadRegions(value);
    }
  }

  private get _destinationOptions(): Array<{ name: string; value: string; selected?: boolean }> {
    const options: Array<{ name: string; value: string; selected?: boolean }> = [
      {
        name: localizeTerm(this, "merchelloShipping_selectDestination", "Select a destination..."),
        value: "",
        selected: !this._countryCode,
      },
    ];

    this._countries.forEach((c) => {
      options.push({
        name: c.name,
        value: c.code,
        selected: c.code === this._countryCode,
      });
    });

    if (
      this._countryCode &&
      !this._countries.some((c) => c.code.toUpperCase() === this._countryCode.toUpperCase())
    ) {
      options.push({
        name: this.data?.exclusion?.regionDisplay || this._countryCode,
        value: this._countryCode,
        selected: true,
      });
    }

    return options;
  }

  private get _regionOptions(): Array<{ name: string; value: string; selected?: boolean }> {
    const options: Array<{ name: string; value: string; selected?: boolean }> = [
      {
        name: localizeTerm(this, "merchelloShipping_entireCountryAllRegions", "Entire country (all regions)"),
        value: "",
        selected: !this._regionCode,
      },
    ];

    this._regions.forEach((r) => {
      options.push({
        name: r.name,
        value: r.regionCode,
        selected: r.regionCode === this._regionCode,
      });
    });

    return options;
  }

  private get _loadError(): string | null {
    return this._countriesLoadError ?? this._regionsLoadError;
  }

  private async _retryLoad(): Promise<void> {
    await Promise.all([
      this._countriesLoadError !== null ? this._loadCountries() : undefined,
      this._regionsLoadError !== null ? this._loadRegions(this._countryCode) : undefined,
    ]);
  }

  private async _save(): Promise<void> {
    if (this._loadError !== null) return;

    if (!this._countryCode) {
      this.#notificationContext?.peek("warning", {
        data: {
          headline: localizeTerm(this, "merchelloShipping_validation", "Validation"),
          message: localizeTerm(this, "merchelloShipping_destinationCountryRequired", "Destination country is required"),
        },
      });
      return;
    }

    this._isSaving = true;

    this.modalContext?.setValue({
      isSaved: true,
      exclusion: {
        countryCode: this._countryCode.toUpperCase(),
        regionCode: this._regionCode.toUpperCase() || undefined,
      },
    });
    this.modalContext?.submit();
    this._isSaving = false;
  }

  private _close(): void {
    this.modalContext?.reject();
  }

  override render() {
    const isEditing = !!this.data?.exclusion;
    const modalHeadline = isEditing
      ? localizeTerm(this, "merchelloShipping_editDestinationExclusion", "Edit Destination Exclusion")
      : localizeTerm(this, "merchelloShipping_addDestinationExclusion", "Add Destination Exclusion");
    const submitLabel = isEditing
      ? localizeTerm(this, "merchelloShipping_saveExclusion", "Save Exclusion")
      : localizeTerm(this, "merchelloShipping_addExclusion", "Add Exclusion");

    return html`
      <umb-body-layout headline=${modalHeadline}>
        <div class="form-content">
          ${this._loadError !== null
            ? html`<merchello-load-error .message=${this._loadError} @retry=${this._retryLoad}></merchello-load-error>`
            : nothing}

          <div class="info-box">
            <uui-icon name="icon-alert"></uui-icon>
            <span>${localizeTerm(this, "merchelloShipping_destinationExclusionInfo", "Excluded destinations will not see this shipping option during basket estimate or checkout.")}</span>
          </div>

          <uui-form-layout-item>
            <uui-label slot="label" for="countryCode" required>${localizeTerm(this, "merchelloShipping_destinationCountry", "Destination Country")}</uui-label>
            ${this._isLoadingCountries
              ? html`<uui-loader></uui-loader>`
              : html`
                  <uui-select
                    id="countryCode"
                    label=${localizeTerm(this, "merchelloShipping_destinationCountry", "Destination Country")}
                    .options=${this._destinationOptions}
                    @change=${this._handleCountryChange}
                  ></uui-select>
                `}
          </uui-form-layout-item>

          ${this._countryCode
            ? html`
                <uui-form-layout-item>
                  <uui-label slot="label" for="stateCode">${localizeTerm(this, "merchelloShipping_regionOptional", "County / State (Optional)")}</uui-label>
                  ${this._isLoadingRegions
                    ? html`<uui-loader></uui-loader>`
                    : this._regions.length > 0
                      ? html`
                          <uui-select
                            id="stateCode"
                            label=${localizeTerm(this, "merchelloShipping_destinationRegion", "Destination region")}
                            .options=${this._regionOptions}
                            @change=${(e: Event) => (this._regionCode = (e.target as HTMLSelectElement).value)}
                          ></uui-select>
                        `
                      : html`
                          <uui-input
                            id="stateCode"
                            label=${localizeTerm(this, "merchelloShipping_destinationRegionCode", "Destination region code")}
                            .value=${this._regionCode}
                            @input=${(e: InputEvent) => (this._regionCode = (e.target as HTMLInputElement).value)}
                            placeholder=${localizeTerm(this, "merchelloShipping_optionalRegionCode", "Optional region code")}
                          ></uui-input>
                        `}
                </uui-form-layout-item>
              `
            : nothing}
        </div>

        <div slot="actions">
          <uui-button
            look="secondary"
            label=${localizeTerm(this, "merchelloCommon_cancel", "Cancel")}
            @click=${this._close}>
            ${localizeTerm(this, "merchelloCommon_cancel", "Cancel")}
          </uui-button>
          <uui-button
            look="primary"
            color="positive"
            label=${submitLabel}
            ?disabled=${this._isSaving || this._loadError !== null || !this._countryCode}
            @click=${this._save}
          >
            ${submitLabel}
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

    .form-content {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-5);
    }

    .info-box {
      display: flex;
      gap: var(--uui-size-space-3);
      padding: var(--uui-size-space-4);
      background: var(--uui-color-surface-alt);
      border: 1px solid var(--uui-color-border);
      border-radius: var(--uui-border-radius);
      font-size: 0.8125rem;
      color: var(--uui-color-text-alt);
      line-height: 1.5;
    }

    .info-box uui-icon {
      flex-shrink: 0;
      color: var(--uui-color-danger);
    }

    uui-select,
    uui-input {
      width: 100%;
    }

    [slot="actions"] {
      display: flex;
      gap: var(--uui-size-space-3);
    }
  `,
  ];
}

export default MerchelloShippingDestinationExclusionModalElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-shipping-destination-exclusion-modal": MerchelloShippingDestinationExclusionModalElement;
  }
}

