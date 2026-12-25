import { html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbModalBaseElement } from "@umbraco-cms/backoffice/modal";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import { MerchelloApi } from "@api/merchello-api.js";
import { getCurrencySymbol, getStoreSettings } from "@api/store-settings.js";
import { formatCurrency, getCurrencyStep } from "@shared/utils/formatting.js";
import { COUNTRY_GROUP_PRESETS, getMatchingPresetCodes } from "@shared/utils/country-presets.js";
import type { CreateShippingCostDto, ShippingCostDto } from "@shipping/types/shipping.types.js";
import type { ShippingCostModalData, ShippingCostModalValue } from "@shipping/modals/shipping-cost-modal.token.js";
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

@customElement("merchello-shipping-cost-modal")
export class MerchelloShippingCostModalElement extends UmbModalBaseElement<
  ShippingCostModalData,
  ShippingCostModalValue
> {
  @state() private _isSaving = false;
  @state() private _isLoadingCountries = true;
  @state() private _countriesLoadError: string | null = null;
  @state() private _regionsLoadError: string | null = null;
  @state() private _isLoadingRegions = false;

  // Single-item edit state
  @state() private _countryCode = "";
  @state() private _regionCode = "";

  // Multi-country add / bulk update state
  @state() private _selectedCountryCodes: string[] = [];
  @state() private _countrySearch = "";
  @state() private _updateExisting = false;

  // Shared pricing state
  @state() private _costInput = "0";
  @state() private _currencySymbol = getCurrencySymbol();
  @state() private _countries: CountryOption[] = [];
  @state() private _regions: RegionOption[] = [];

  #notificationContext?: UmbNotificationContext;

  constructor() {
    super();
    this.consumeContext(UMB_NOTIFICATION_CONTEXT, (context) => {
      this.#notificationContext = context;
    });
  }

  private get _isEditing(): boolean {
    return !!this.data?.cost;
  }

  override connectedCallback(): void {
    super.connectedCallback();
    this._loadCurrencySymbol();
    this._loadCountries();

    if (this.data?.cost) {
      this._countryCode = this.data.cost.countryCode.toUpperCase();
      this._regionCode = this.data.cost.regionCode?.toUpperCase() ?? "";
      this._costInput = String(this.data.cost.cost);

      if (this._countryCode && this._countryCode !== "*") {
        this._loadRegions(this._countryCode);
      }
    } else if (this.data?.bulkMode) {
      this._updateExisting = true;
      const existingCountryCodes = Array.from(
        new Set(
          (this.data.existingCosts ?? [])
            .filter((c) => !c.regionCode)
            .map((c) => c.countryCode.toUpperCase()),
        ),
      );
      this._selectedCountryCodes = existingCountryCodes;
      if (this.data.existingCosts && this.data.existingCosts.length > 0) {
        this._costInput = String(this.data.existingCosts[0].cost);
      }
    }
  }

  private async _loadCurrencySymbol(): Promise<void> {
    try {
      await getStoreSettings();
      this._currencySymbol = getCurrencySymbol();
    } catch {
      this._currencySymbol = getCurrencySymbol();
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
      const { data, error } = await MerchelloApi.getCountries();
      this._countriesLoadError = error?.message ?? null;
      if (data) {
        this._countries = data;
      }
    }

    this._isLoadingCountries = false;
  }

  private async _loadRegions(countryCode: string): Promise<void> {
    if (!countryCode || countryCode === "*") {
      this._regions = [];
      this._regionsLoadError = null;
      this._isLoadingRegions = false;
      return;
    }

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

  private _getExistingCostMap(): Map<string, ShippingCostDto> {
    const map = new Map<string, ShippingCostDto>();
    for (const cost of this.data?.existingCosts ?? []) {
      if (!cost.regionCode) {
        map.set(cost.countryCode.toUpperCase(), cost);
      }
    }
    return map;
  }

  private _getFilteredCountries(): CountryOption[] {
    const query = this._countrySearch.trim().toLowerCase();
    if (!query) {
      return this._countries;
    }
    return this._countries.filter(
      (c) => c.name.toLowerCase().includes(query) || c.code.toLowerCase().includes(query),
    );
  }

  private _handleCountryChange(e: Event): void {
    const value = (e.target as HTMLSelectElement).value.toUpperCase();
    this._countryCode = value;
    this._regionCode = "";
    this._regions = [];
    this._regionsLoadError = null;

    if (value && value !== "*") {
      this._loadRegions(value);
    }
  }

  private _applySelectedCountries(nextCodes: string[]): void {
    this._selectedCountryCodes = nextCodes;
    const existingMap = this._getExistingCostMap();
    if (nextCodes.some((c) => existingMap.has(c)) && this.data?.bulkMode) {
      this._updateExisting = true;
    }

    if (nextCodes.length === 1 && nextCodes[0] !== "*") {
      const single = nextCodes[0];
      if (this._countryCode !== single) {
        this._countryCode = single;
        this._regionCode = "";
        this._loadRegions(single);
      }
    } else {
      this._countryCode = nextCodes.length === 1 ? nextCodes[0] : "";
      this._regionCode = "";
      this._regions = [];
      this._regionsLoadError = null;
    }
  }

  private _toggleCountrySelection(code: string, checked: boolean): void {
    const normalized = code.toUpperCase();
    const next = checked
      ? Array.from(new Set([...this._selectedCountryCodes, normalized]))
      : this._selectedCountryCodes.filter((c) => c !== normalized);
    this._applySelectedCountries(next);
  }

  private _applyPreset(codes: readonly string[]): void {
    const availableSet = new Set(this._countries.map((c) => c.code.toUpperCase()));
    const matching = codes.filter((c) => availableSet.has(c.toUpperCase())).map((c) => c.toUpperCase());
    if (matching.length === 0) return;

    const allAlreadySelected = matching.every((c) => this._selectedCountryCodes.includes(c));
    if (allAlreadySelected) {
      const removeSet = new Set(matching);
      this._applySelectedCountries(this._selectedCountryCodes.filter((c) => !removeSet.has(c)));
    } else {
      this._applySelectedCountries(Array.from(new Set([...this._selectedCountryCodes, ...matching])));
    }
  }

  private _selectFiltered(): void {
    const filteredCodes = this._getFilteredCountries().map((c) => c.code.toUpperCase());
    this._applySelectedCountries(Array.from(new Set([...this._selectedCountryCodes, ...filteredCodes])));
  }

  private _selectExisting(): void {
    const existingCodes = Array.from(this._getExistingCostMap().keys());
    if (existingCodes.length > 0) {
      this._updateExisting = true;
      this._applySelectedCountries(existingCodes);
    }
  }

  private _clearSelection(): void {
    this._applySelectedCountries([]);
  }

  /** Options for destination dropdown (edit mode) */
  private get _destinationOptions(): Array<{ name: string; value: string; selected?: boolean }> {
    const options: Array<{ name: string; value: string; selected?: boolean }> = [
      {
        name: localizeTerm(this, "merchelloShipping_selectDestination", "Select a destination..."),
        value: "",
        selected: !this._countryCode,
      },
      {
        name: localizeTerm(this, "merchelloShipping_allDestinationsDefaultRate", "* All Destinations (Default Rate)"),
        value: "*",
        selected: this._countryCode === "*",
      },
    ];

    this._countries.forEach((c) => {
      options.push({
        name: `${c.name} (${c.code})`,
        value: c.code,
        selected: c.code.toUpperCase() === this._countryCode.toUpperCase(),
      });
    });

    // Preserve existing country even if it was later removed from the warehouse's service regions
    if (
      this._countryCode &&
      this._countryCode !== "*" &&
      !this._countries.some((c) => c.code.toUpperCase() === this._countryCode.toUpperCase())
    ) {
      options.push({
        name: this._countryCode,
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

    this._regions.forEach((r) => {
      options.push({
        name: r.name,
        value: r.regionCode,
        selected: r.regionCode.toUpperCase() === this._regionCode.toUpperCase(),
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

    const parsedCost = Number.parseFloat(this._costInput.trim());
    if (!Number.isFinite(parsedCost) || parsedCost < 0) {
      this.#notificationContext?.peek("warning", {
        data: {
          headline: localizeTerm(this, "merchelloShipping_validation", "Validation"),
          message: localizeTerm(this, "merchelloShipping_costNonNegative", "Cost must be 0 or greater"),
        },
      });
      return;
    }

    if (this._isEditing) {
      if (!this._countryCode) {
        this.#notificationContext?.peek("warning", {
          data: {
            headline: localizeTerm(this, "merchelloShipping_validation", "Validation"),
            message: localizeTerm(this, "merchelloShipping_countryCodeRequired", "Country code is required"),
          },
        });
        return;
      }

      this._isSaving = true;
      const dto: CreateShippingCostDto = {
        countryCode: this._countryCode.toUpperCase(),
        regionCode: this._countryCode === "*" ? undefined : this._regionCode.toUpperCase() || undefined,
        cost: parsedCost,
      };

      try {
        const result = await MerchelloApi.updateShippingCost(this.data!.cost!.id, dto);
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
            message: localizeTerm(this, "merchelloShipping_costUpdated", "Cost updated"),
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
      return;
    }

    // Add / Bulk Update mode
    if (this._selectedCountryCodes.length === 0) {
      this.#notificationContext?.peek("warning", {
        data: {
          headline: localizeTerm(this, "merchelloShipping_validation", "Validation"),
          message: localizeTerm(this, "merchelloShipping_countryCodeRequired", "Country code is required"),
        },
      });
      return;
    }

    const optionId = this.data?.optionId;
    if (!optionId) return;

    this._isSaving = true;

    try {
      const singleCountry = this._selectedCountryCodes.length === 1 ? this._selectedCountryCodes[0] : null;
      const singleRegion =
        singleCountry && singleCountry !== "*" ? this._regionCode.trim().toUpperCase() || undefined : undefined;

      const batchResult = await MerchelloApi.batchUpsertShippingCosts(optionId, {
        countryCodes: this._selectedCountryCodes,
        regionCode: singleRegion,
        cost: parsedCost,
        updateExisting: this._updateExisting,
      });

      if (batchResult.error) {
        this.#notificationContext?.peek("danger", {
          data: {
            headline: localizeTerm(this, "merchelloStatus_error", "Error"),
            message: batchResult.error.message,
          },
        });
        this._isSaving = false;
        return;
      }

      const summary = batchResult.data;
      const message =
        summary && (this._selectedCountryCodes.length > 1 || this._updateExisting)
          ? localizeTerm(
              this,
              "merchelloShipping_bulkCostsSavedSummary",
              "%0% added, %1% updated, %2% skipped",
              summary.createdCount,
              summary.updatedCount,
              summary.skippedCount,
            )
          : localizeTerm(this, "merchelloShipping_costAdded", "Cost added");

      this.#notificationContext?.peek("positive", {
        data: {
          headline: localizeTerm(this, "merchelloStatus_success", "Success"),
          message,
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

  private _renderMultiDestinationPicker(): unknown {
    if (this._isLoadingCountries) {
      return html`<uui-loader></uui-loader>`;
    }

    const availableSet = new Set(this._countries.map((c) => c.code.toUpperCase()));
    const existingMap = this._getExistingCostMap();
    const filteredCountries = this._getFilteredCountries();
    const showAllDestinations =
      !this._countrySearch.trim() ||
      "all destinations default rate *".includes(this._countrySearch.trim().toLowerCase());
    const hasSelectedExisting = this._selectedCountryCodes.some((c) => existingMap.has(c));

    return html`
      <div class="multi-country-picker">
        <div class="picker-toolbar">
          <uui-input
            label=${localizeTerm(this, "merchelloShipping_searchCountries", "Search countries...")}
            placeholder=${localizeTerm(this, "merchelloShipping_searchCountries", "Search countries...")}
            .value=${this._countrySearch}
            @input=${(e: InputEvent) => (this._countrySearch = (e.target as HTMLInputElement).value)}
          ></uui-input>
          <span class="selected-count">
            ${localizeTerm(
              this,
              "merchelloShipping_countriesSelectedCount",
              "%0% selected",
              this._selectedCountryCodes.length,
            )}
          </span>
        </div>

        <div class="preset-bar">
          <span class="preset-label">${localizeTerm(this, "merchelloShipping_quickSelect", "Quick select")}:</span>
          ${COUNTRY_GROUP_PRESETS.map((preset) => {
            const matching = getMatchingPresetCodes(preset, availableSet);
            if (matching.length === 0) return nothing;
            const isAllSelected = matching.every((code) => this._selectedCountryCodes.includes(code));
            return html`
              <uui-button
                compact
                look=${isAllSelected ? "primary" : "outline"}
                label=${localizeTerm(this, preset.labelKey, preset.defaultLabel)}
                @click=${() => this._applyPreset(matching)}>
                ${localizeTerm(this, preset.labelKey, preset.defaultLabel)}
              </uui-button>
            `;
          })}
          ${existingMap.size > 0
            ? html`
                <uui-button
                  compact
                  look="secondary"
                  label=${localizeTerm(this, "merchelloShipping_selectExisting", "Select existing")}
                  @click=${this._selectExisting}>
                  ${localizeTerm(this, "merchelloShipping_selectExisting", "Select existing")}
                </uui-button>
              `
            : nothing}
          <uui-button
            compact
            look="secondary"
            label=${localizeTerm(this, "merchelloShipping_selectFiltered", "Select filtered")}
            ?disabled=${filteredCountries.length === 0}
            @click=${this._selectFiltered}>
            ${localizeTerm(this, "merchelloShipping_selectFiltered", "Select filtered")}
          </uui-button>
          <uui-button
            compact
            look="secondary"
            label=${localizeTerm(this, "merchelloShipping_clearSelection", "Clear")}
            ?disabled=${this._selectedCountryCodes.length === 0}
            @click=${this._clearSelection}>
            ${localizeTerm(this, "merchelloShipping_clearSelection", "Clear")}
          </uui-button>
        </div>

        <div class="country-checklist" role="group" aria-label=${localizeTerm(this, "merchelloShipping_selectCountries", "Select countries")}>
          ${showAllDestinations
            ? html`
                <div class="country-item worldwide-item ${this._selectedCountryCodes.includes("*") ? "selected" : ""}">
                  <uui-checkbox
                    data-country-code="*"
                    label=${localizeTerm(this, "merchelloShipping_allDestinationsDefaultRate", "* All Destinations (Default Rate)")}
                    .checked=${this._selectedCountryCodes.includes("*")}
                    @change=${(e: Event) => this._toggleCountrySelection("*", (e.target as HTMLInputElement).checked)}
                  ></uui-checkbox>
                  ${existingMap.has("*")
                    ? html`
                        <uui-tag look="secondary">
                          ${localizeTerm(
                            this,
                            "merchelloShipping_currentRateBadge",
                            "Current: %0%",
                            formatCurrency(existingMap.get("*")!.cost),
                          )}
                        </uui-tag>
                      `
                    : nothing}
                </div>
              `
            : nothing}
          ${filteredCountries.length === 0 && !showAllDestinations
            ? html`<p class="empty-filter">${localizeTerm(this, "merchelloShipping_noCountriesMatchFilter", "No matching countries found")}</p>`
            : filteredCountries.map((country) => {
                const code = country.code.toUpperCase();
                const isChecked = this._selectedCountryCodes.includes(code);
                const existing = existingMap.get(code);
                return html`
                  <div class="country-item ${isChecked ? "selected" : ""}">
                    <uui-checkbox
                      data-country-code=${code}
                      label=${country.name}
                      .checked=${isChecked}
                      @change=${(e: Event) => this._toggleCountrySelection(code, (e.target as HTMLInputElement).checked)}
                    ></uui-checkbox>
                    <span class="country-code">${code}</span>
                    ${existing
                      ? html`
                          <uui-tag look="secondary">
                            ${localizeTerm(
                              this,
                              "merchelloShipping_currentRateBadge",
                              "Current: %0%",
                              formatCurrency(existing.cost),
                            )}
                          </uui-tag>
                        `
                      : nothing}
                  </div>
                `;
              })}
        </div>

        ${hasSelectedExisting || this.data?.bulkMode
          ? html`
              <div class="update-existing-row">
                <uui-checkbox
                  label=${localizeTerm(this, "merchelloShipping_updateExistingRates", "Update existing rates")}
                  .checked=${this._updateExisting}
                  @change=${(e: Event) => (this._updateExisting = (e.target as HTMLInputElement).checked)}
                ></uui-checkbox>
                <span class="update-existing-hint">
                  ${localizeTerm(
                    this,
                    "merchelloShipping_updateExistingRatesHint",
                    "Overwrite existing country-level rates for selected destinations",
                  )}
                </span>
              </div>
            `
          : nothing}
      </div>
    `;
  }

  override render() {
    const isEditing = this._isEditing;
    const isBulkMode = !isEditing && !!this.data?.bulkMode;
    const modalHeadline = isEditing
      ? localizeTerm(this, "merchelloShipping_editShippingRate", "Edit Shipping Rate")
      : isBulkMode
        ? localizeTerm(this, "merchelloShipping_bulkUpdateRates", "Bulk Update Rates")
        : localizeTerm(this, "merchelloShipping_addShippingRate", "Add Shipping Rate");
    const submitLabel = isEditing
      ? localizeTerm(this, "merchelloShipping_saveRate", "Save Rate")
      : this._selectedCountryCodes.length > 1
        ? `${localizeTerm(this, "merchelloShipping_saveRate", "Save Rate")} (${this._selectedCountryCodes.length})`
        : localizeTerm(this, "merchelloShipping_addRate", "Add Rate");
    const singleSelectedCountry = isEditing
      ? this._countryCode
      : this._selectedCountryCodes.length === 1
        ? this._selectedCountryCodes[0]
        : "";
    const showRegionSelector = !!singleSelectedCountry && singleSelectedCountry !== "*";
    const canSubmit = isEditing ? !!this._countryCode : this._selectedCountryCodes.length > 0;

    return html`
      <umb-body-layout headline=${modalHeadline}>
        <div class="form-content">
          ${this._loadError !== null
            ? html`<merchello-load-error .message=${this._loadError} @retry=${this._retryLoad}></merchello-load-error>`
            : nothing}

          <div class="info-box">
            <uui-icon name="icon-info"></uui-icon>
            <span>${localizeTerm(this, "merchelloShipping_costModalInfo", 'Set the shipping cost for a specific destination. Use "All Destinations" as a default rate that applies when no specific rate is configured.')}</span>
          </div>

          <uui-box>
            <uui-form-layout-item>
              <uui-label slot="label" for="countryCode" required>${localizeTerm(this, "merchelloShipping_destination", "Destination")}</uui-label>
              ${isEditing
                ? this._isLoadingCountries
                  ? html`<uui-loader></uui-loader>`
                  : html`
                      <uui-select
                        id="countryCode"
                        label=${localizeTerm(this, "merchelloShipping_destinationCountry", "Destination Country")}
                        .options=${this._destinationOptions}
                        @change=${this._handleCountryChange}
                      ></uui-select>
                    `
                : this._renderMultiDestinationPicker()}
              <div slot="description">${localizeTerm(this, "merchelloShipping_costDestinationDescription", "Choose a specific country or set a default rate for all destinations")}</div>
            </uui-form-layout-item>

            ${showRegionSelector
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
                    <div slot="description">${localizeTerm(this, "merchelloShipping_costRegionDescription", "Optionally set a rate for a specific county, state, or province")}</div>
                  </uui-form-layout-item>
                `
              : nothing}

            <uui-form-layout-item>
              <uui-label slot="label" for="cost" required>${localizeTerm(this, "merchelloShipping_shippingRate", "Shipping Rate")}</uui-label>
              <div class="cost-input-wrapper">
                <span class="currency-symbol">${this._currencySymbol}</span>
                <uui-input
                  id="cost"
                  label=${localizeTerm(this, "merchelloShipping_shippingRate", "Shipping Rate")}
                  type="number"
                  step=${getCurrencyStep()}
                  min="0"
                  .value=${this._costInput}
                  @input=${(e: InputEvent) => (this._costInput = (e.target as HTMLInputElement).value)}
                  placeholder="0.00"
                ></uui-input>
              </div>
              <div slot="description">${localizeTerm(this, "merchelloShipping_shippingRateDescription", "The shipping cost charged to customers for this destination")}</div>
            </uui-form-layout-item>
          </uui-box>
        </div>

        <uui-button
          slot="actions"
          look="secondary"
          label=${localizeTerm(this, "merchelloCommon_cancel", "Cancel")}
          @click=${this._close}>
          ${localizeTerm(this, "merchelloCommon_cancel", "Cancel")}
        </uui-button>
        <uui-button
          slot="actions"
          look="primary"
          color="positive"
          label=${submitLabel}
          ?disabled=${this._isSaving || this._loadError !== null || !canSubmit}
          @click=${this._save}>
          ${this._isSaving ? html`<uui-loader-circle></uui-loader-circle>` : nothing}
          ${submitLabel}
        </uui-button>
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

      .multi-country-picker {
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-3);
      }

      .picker-toolbar {
        display: flex;
        align-items: center;
        gap: var(--uui-size-space-3);
      }

      .picker-toolbar uui-input {
        flex: 1;
      }

      .selected-count {
        font-size: 0.8125rem;
        font-weight: 600;
        color: var(--uui-color-interactive);
        white-space: nowrap;
      }

      .preset-bar {
        display: flex;
        flex-wrap: wrap;
        align-items: center;
        gap: var(--uui-size-space-2);
      }

      .preset-label {
        font-size: 0.75rem;
        font-weight: 600;
        color: var(--uui-color-text-alt);
      }

      .country-checklist {
        max-height: 260px;
        overflow-y: auto;
        border: 1px solid var(--uui-color-border);
        border-radius: var(--uui-border-radius);
        background: var(--uui-color-surface);
      }

      .country-item {
        display: flex;
        align-items: center;
        gap: var(--uui-size-space-2);
        padding: var(--uui-size-space-2) var(--uui-size-space-3);
        border-bottom: 1px solid var(--uui-color-border);
        font-size: 0.875rem;
      }

      .country-item uui-checkbox {
        flex: 1;
      }

      .country-item:last-child {
        border-bottom: none;
      }

      .country-item:hover {
        background: var(--uui-color-surface-alt);
      }

      .country-item.selected {
        background: color-mix(in srgb, var(--uui-color-interactive) 8%, var(--uui-color-surface));
      }

      .worldwide-item {
        font-weight: 600;
        background: var(--uui-color-surface-alt);
      }

      .country-code {
        font-family: monospace;
        font-size: 0.75rem;
        color: var(--uui-color-text-alt);
      }

      .empty-filter {
        margin: 0;
        padding: var(--uui-size-space-4);
        text-align: center;
        font-size: 0.8125rem;
        color: var(--uui-color-text-alt);
      }

      .update-existing-row {
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-1);
        padding: var(--uui-size-space-2) var(--uui-size-space-3);
        background: var(--uui-color-surface-alt);
        border-radius: var(--uui-border-radius);
      }

      .update-existing-hint {
        font-size: 0.75rem;
        color: var(--uui-color-text-alt);
        padding-inline-start: 26px;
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

      [slot="description"] {
        font-size: 0.8125rem;
        color: var(--uui-color-text-alt);
        margin-top: var(--uui-size-space-1);
      }
    `,
  ];
}

export default MerchelloShippingCostModalElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-shipping-cost-modal": MerchelloShippingCostModalElement;
  }
}
