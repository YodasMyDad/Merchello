import { html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbModalBaseElement } from "@umbraco-cms/backoffice/modal";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import { MerchelloApi } from "@api/merchello-api.js";
import { getCurrencySymbol, getMeasurementSystem, getStoreSettings } from "@api/store-settings.js";
import { getCurrencyStep } from "@shared/utils/formatting.js";
import {
  displayWeightToKg,
  getWeightUnitLabel,
  kgToDisplayWeight,
  type MeasurementSystem,
} from "@shared/utils/measurement.js";
import type { CreateShippingWeightTierDto } from "@shipping/types/shipping.types.js";
import type { ShippingWeightTierModalData, ShippingWeightTierModalValue } from "@shipping/modals/shipping-weight-tier-modal.token.js";
import { modalLayoutStyles } from "@shared/styles/modal-layout.styles.js";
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

@customElement("merchello-shipping-weight-tier-modal")
export class MerchelloShippingWeightTierModalElement extends UmbModalBaseElement<
  ShippingWeightTierModalData,
  ShippingWeightTierModalValue
> {
  @state() private _isSaving = false;
  @state() private _isLoadingCountries = true;
  @state() private _countriesLoadError: string | null = null;
  @state() private _regionsLoadError: string | null = null;
  @state() private _isLoadingRegions = false;
  @state() private _countryCode = "";
  @state() private _regionCode = "";
  @state() private _minWeightKg = 0;
  @state() private _maxWeightKg: number | null = null;
  @state() private _surcharge = 0;
  @state() private _currencySymbol = getCurrencySymbol();
  @state() private _measurementSystem: MeasurementSystem = getMeasurementSystem();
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
    this._loadCurrencySymbol();
    this._loadCountries();

    if (this.data?.tier) {
      this._countryCode = this.data.tier.countryCode;
      this._regionCode = this.data.tier.regionCode ?? "";
      this._minWeightKg = this.data.tier.minWeightKg;
      this._maxWeightKg = this.data.tier.maxWeightKg ?? null;
      this._surcharge = this.data.tier.surcharge;

      // Load regions if editing and country is set
      if (this._countryCode && this._countryCode !== "*") {
        this._loadRegions(this._countryCode);
      }
    }
  }

  private async _loadCurrencySymbol(): Promise<void> {
    try {
      await getStoreSettings();
      this._currencySymbol = getCurrencySymbol();
      this._measurementSystem = getMeasurementSystem();
    } catch {
      this._currencySymbol = getCurrencySymbol();
      this._measurementSystem = getMeasurementSystem();
    }
  }

  private async _loadCountries(): Promise<void> {
    this._isLoadingCountries = true;

    // Use warehouse-filtered destinations if warehouseId is provided
    if (this.data?.warehouseId) {
      const { data, error } = await MerchelloApi.getAvailableDestinationsForWarehouse(this.data.warehouseId);
      this._countriesLoadError = error?.message ?? null;
      if (data) {
        this._countries = data;
      }
    } else {
      // Fallback to all countries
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

    // Use warehouse-filtered regions if warehouseId is provided
    if (this.data?.warehouseId) {
      const { data, error } = await MerchelloApi.getAvailableRegionsForWarehouse(this.data.warehouseId, countryCode);
      this._regionsLoadError = error?.message ?? null;
      if (data) {
        this._regions = data;
      }
    } else {
      // Fallback to all regions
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

    if (value && value !== "*") {
      this._loadRegions(value);
    }
  }

  /** Options for destination dropdown */
  private get _destinationOptions(): Array<{ name: string; value: string; selected?: boolean }> {
    const options: Array<{ name: string; value: string; selected?: boolean }> = [
      {
        name: localizeTerm(this, "merchelloShipping_selectDestination", "Select a destination..."),
        value: "",
        selected: !this._countryCode,
      },
      {
        name: localizeTerm(this, "merchelloShipping_allDestinationsDefault", "* All Destinations (Default)"),
        value: "*",
        selected: this._countryCode === "*",
      },
    ];

    this._countries.forEach(c => {
      options.push({
        name: c.name,
        value: c.code,
        selected: c.code === this._countryCode
      });
    });

    if (
      this._countryCode &&
      this._countryCode !== "*" &&
      !this._countries.some((c) => c.code.toUpperCase() === this._countryCode.toUpperCase())
    ) {
      options.push({
        name: this.data?.tier?.regionDisplay || this._countryCode,
        value: this._countryCode,
        selected: true,
      });
    }

    return options;
  }

  /** Options for region dropdown */
  private get _regionOptions(): Array<{ name: string; value: string; selected?: boolean }> {
    const options: Array<{ name: string; value: string; selected?: boolean }> = [
      {
        name: localizeTerm(this, "merchelloShipping_entireCountryAllRegions", "Entire country (all regions)"),
        value: "",
        selected: !this._regionCode,
      },
    ];

    this._regions.forEach(r => {
      options.push({
        name: r.name,
        value: r.regionCode,
        selected: r.regionCode === this._regionCode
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
          message: localizeTerm(this, "merchelloShipping_countryCodeRequired", "Country code is required"),
        },
      });
      return;
    }

    if (this._minWeightKg < 0) {
      this.#notificationContext?.peek("warning", {
        data: {
          headline: localizeTerm(this, "merchelloShipping_validation", "Validation"),
          message: localizeTerm(this, "merchelloShipping_minWeightNonNegative", "Minimum weight must be 0 or greater"),
        },
      });
      return;
    }

    if (this._maxWeightKg !== null && this._maxWeightKg <= this._minWeightKg) {
      this.#notificationContext?.peek("warning", {
        data: {
          headline: localizeTerm(this, "merchelloShipping_validation", "Validation"),
          message: localizeTerm(
            this,
            "merchelloShipping_maxWeightGreaterThanMin",
            "Maximum weight must be greater than minimum weight",
          ),
        },
      });
      return;
    }

    if (this._surcharge < 0) {
      this.#notificationContext?.peek("warning", {
        data: {
          headline: localizeTerm(this, "merchelloShipping_validation", "Validation"),
          message: localizeTerm(this, "merchelloShipping_surchargeNonNegative", "Surcharge must be 0 or greater"),
        },
      });
      return;
    }

    this._isSaving = true;

    const dto: CreateShippingWeightTierDto = {
      countryCode: this._countryCode.toUpperCase(),
      regionCode: this._regionCode.toUpperCase() || undefined,
      minWeightKg: this._minWeightKg,
      maxWeightKg: this._maxWeightKg ?? undefined,
      surcharge: this._surcharge,
    };

    try {
      const result = this.data?.tier
        ? await MerchelloApi.updateShippingWeightTier(this.data.tier.id, dto)
        : await MerchelloApi.addShippingWeightTier(this.data?.optionId!, dto);

      if (result.error) {
        this.#notificationContext?.peek("danger", {
          data: {
            headline: localizeTerm(this, "merchelloStatus_error", "Error"),
            message: result.error.message,
          },
        });
        this._isSaving = false;
        return;
      }

      this.#notificationContext?.peek("positive", {
        data: {
          headline: localizeTerm(this, "merchelloStatus_success", "Success"),
          message: this.data?.tier
            ? localizeTerm(this, "merchelloShipping_weightTierUpdated", "Weight tier updated")
            : localizeTerm(this, "merchelloShipping_weightTierAdded", "Weight tier added"),
        },
      });

      this.modalContext?.setValue({ isSaved: true });
      this.modalContext?.submit();
    } catch (err) {
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(this, "merchelloStatus_error", "Error"),
          message:
            err instanceof Error
              ? err.message
              : localizeTerm(this, "merchelloCommon_failedToSave", "Failed to save changes"),
        },
      });
    }

    this._isSaving = false;
  }

  private _close(): void {
    this.modalContext?.reject();
  }

  override render() {
    const isEditing = !!this.data?.tier;
    const modalHeadline = isEditing
      ? localizeTerm(this, "merchelloShipping_editWeightSurcharge", "Edit Weight Surcharge")
      : localizeTerm(this, "merchelloShipping_addWeightSurcharge", "Add Weight Surcharge");
    const submitLabel = isEditing
      ? localizeTerm(this, "merchelloShipping_saveSurcharge", "Save Surcharge")
      : localizeTerm(this, "merchelloShipping_addSurcharge", "Add Surcharge");
    const weightUnit = getWeightUnitLabel(this._measurementSystem);

    return html`
      <umb-body-layout headline=${modalHeadline}>
        <div class="form-content">
          ${this._loadError !== null
            ? html`<merchello-load-error .message=${this._loadError} @retry=${this._retryLoad}></merchello-load-error>`
            : nothing}

          <!-- Info section -->
          <div class="info-box">
            <uui-icon name="icon-info"></uui-icon>
            <span>${localizeTerm(this, "merchelloShipping_weightTierModalInfo", "Add extra charges based on order weight. Surcharges are added on top of the base shipping rate.")}</span>
          </div>

          <uui-form-layout-item>
            <uui-label slot="label" for="countryCode" required>${localizeTerm(this, "merchelloShipping_destination", "Destination")}</uui-label>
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
            <div slot="description">${localizeTerm(this, "merchelloShipping_weightTierDestinationDescription", "Choose a specific country or apply to all destinations")}</div>
          </uui-form-layout-item>

          ${this._countryCode && this._countryCode !== "*"
            ? html`
                <uui-form-layout-item>
                  <uui-label slot="label" for="stateCode">${localizeTerm(this, "merchelloCommon_region", "County / State")}</uui-label>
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
                            placeholder=${localizeTerm(this, "merchelloShipping_regionCodePlaceholder", "Optional: e.g., CA, NY")}
                          ></uui-input>
                        `}
                  <div slot="description">${localizeTerm(this, "merchelloShipping_weightTierRegionDescription", "Optionally apply to a specific county, state, or province")}</div>
                </uui-form-layout-item>
              `
            : nothing}

          <div class="row">
            <uui-form-layout-item>
              <uui-label slot="label" for="minWeight" required>${localizeTerm(this, "merchelloShipping_minWeightWithUnit", "Min Weight (%0%)", weightUnit)}</uui-label>
              <uui-input
                id="minWeight"
                label=${localizeTerm(this, "merchelloShipping_minimumWeight", "Minimum weight")}
                type="number"
                step="0.01"
                min="0"
                .value=${String(kgToDisplayWeight(this._minWeightKg, this._measurementSystem) ?? 0)}
                @input=${(e: InputEvent) => {
                  const displayVal = parseFloat((e.target as HTMLInputElement).value);
                  this._minWeightKg = Number.isFinite(displayVal)
                    ? (displayWeightToKg(displayVal, this._measurementSystem) ?? 0)
                    : 0;
                }}
                placeholder="0"
              ></uui-input>
            </uui-form-layout-item>

            <uui-form-layout-item>
              <uui-label slot="label" for="maxWeight">${localizeTerm(this, "merchelloShipping_maxWeightWithUnit", "Max Weight (%0%)", weightUnit)}</uui-label>
              <uui-input
                id="maxWeight"
                label=${localizeTerm(this, "merchelloShipping_maximumWeight", "Maximum weight")}
                type="number"
                step="0.01"
                min="0"
                .value=${this._maxWeightKg != null ? String(kgToDisplayWeight(this._maxWeightKg, this._measurementSystem) ?? "") : ""}
                @input=${(e: InputEvent) => {
                  const val = (e.target as HTMLInputElement).value;
                  const displayVal = val ? parseFloat(val) : NaN;
                  this._maxWeightKg = Number.isFinite(displayVal)
                    ? displayWeightToKg(displayVal, this._measurementSystem)
                    : null;
                }}
                placeholder=${localizeTerm(this, "merchelloShipping_noLimit", "No limit")}
              ></uui-input>
            </uui-form-layout-item>
          </div>

          <uui-form-layout-item>
            <uui-label slot="label" for="surcharge" required>${localizeTerm(this, "merchelloShipping_surcharge", "Surcharge")}</uui-label>
            <div class="cost-input-wrapper">
              <span class="currency-symbol">${this._currencySymbol}</span>
              <uui-input
                id="surcharge"
                label=${localizeTerm(this, "merchelloShipping_weightSurcharge", "Weight surcharge")}
                type="number"
                step=${getCurrencyStep()}
                min="0"
                .value=${this._surcharge.toString()}
                @input=${(e: InputEvent) => (this._surcharge = parseFloat((e.target as HTMLInputElement).value) || 0)}
                placeholder="0.00"
              ></uui-input>
            </div>
            <div slot="description">${localizeTerm(this, "merchelloShipping_surchargeDescription", "Additional cost added to base shipping rate for this weight range")}</div>
          </uui-form-layout-item>
        </div>

        <div slot="actions">
          <uui-button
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
            ${this._isSaving ? html`<uui-loader-circle></uui-loader-circle>` : nothing}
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
      color: var(--uui-color-interactive);
    }

    .row {
      display: grid;
      grid-template-columns: 1fr 1fr;
      gap: var(--uui-size-space-4);
    }

    uui-select,
    uui-input {
      width: 100%;
    }

    .cost-input-wrapper {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
    }

    .currency-symbol {
      font-weight: 600;
      font-size: 1.125rem;
      color: var(--uui-color-text-alt);
    }

    .cost-input-wrapper uui-input {
      flex: 1;
      max-width: 150px;
    }

    [slot="actions"] {
      display: flex;
      gap: var(--uui-size-space-3);
    }

    [slot="description"] {
      font-size: 0.8125rem;
      color: var(--uui-color-text-alt);
      margin-top: var(--uui-size-space-1);
    }
  `,
  ];
}

export default MerchelloShippingWeightTierModalElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-shipping-weight-tier-modal": MerchelloShippingWeightTierModalElement;
  }
}

