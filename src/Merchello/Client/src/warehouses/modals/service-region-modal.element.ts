import { html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbModalBaseElement } from "@umbraco-cms/backoffice/modal";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import type { ServiceRegionModalData, ServiceRegionModalValue } from "@warehouses/modals/service-region-modal.token.js";
import type { CountryInfo, ServiceRegionDto, SubdivisionInfo } from "@warehouses/types/warehouses.types.js";
import { MerchelloApi } from "@api/merchello-api.js";
import { MerchelloMissingChoicesController } from "@shared/controllers/missing-choices.controller.js";
import { badgeStyles } from "@shared/styles/badge.styles.js";
import type { SelectOption } from "@shared/types/index.js";
import { modalLayoutStyles } from "@shared/styles/modal-layout.styles.js";
import { COUNTRY_GROUP_PRESETS, getMatchingPresetCodes } from "@shared/utils/country-presets.js";
import { localizeTerm } from "@localization/utils/localize.js";

@customElement("merchello-service-region-modal")
export class MerchelloServiceRegionModalElement extends UmbModalBaseElement<
  ServiceRegionModalData,
  ServiceRegionModalValue
> {
  // Single-item edit state
  @state() private _countryCode: string = "";
  @state() private _regionCode: string = "";

  // Multi-country add state
  @state() private _selectedCountryCodes: string[] = [];
  @state() private _countrySearch: string = "";
  @state() private _updateExisting: boolean = false;

  // Shared state
  @state() private _isExcluded: boolean = false;
  @state() private _countries: CountryInfo[] = [];
  @state() private _regions: SubdivisionInfo[] = [];
  @state() private _isLoadingCountries: boolean = true;
  @state() private _isLoadingRegions: boolean = false;
  @state() private _isSaving: boolean = false;
  @state() private _errors: Record<string, string> = {};

  #notificationContext?: UmbNotificationContext;

  #missingChoices = new MerchelloMissingChoicesController(this);

  constructor() {
    super();
    this.consumeContext(UMB_NOTIFICATION_CONTEXT, (context) => {
      this.#notificationContext = context;
    });
  }

  private get _isEditing(): boolean {
    return !!this.data?.region;
  }

  override connectedCallback(): void {
    super.connectedCallback();
    this._loadCountries();

    // Load existing data if editing
    if (this.data?.region) {
      this._countryCode = this.data.region.countryCode.toUpperCase();
      this._regionCode = this.data.region.regionCode?.toUpperCase() || "";
      this._isExcluded = this.data.region.isExcluded;
      if (this._countryCode && this._countryCode !== "*") {
        this._loadRegions(this._countryCode);
      }
    }
  }

  private async _loadCountries(): Promise<void> {
    this._isLoadingCountries = true;
    const { data, error } = await MerchelloApi.getLocalityCountries();
    this.#missingChoices.report("countries", error, () => this._loadCountries());
    if (data) {
      this._countries = data;
    }
    this._isLoadingCountries = false;
  }

  private async _loadRegions(countryCode: string): Promise<void> {
    this.#missingChoices.clear("regions");
    if (!countryCode || countryCode === "*") {
      this._regions = [];
      this._isLoadingRegions = false;
      return;
    }

    this._isLoadingRegions = true;
    this._regions = [];

    const { data, error } = await MerchelloApi.getLocalityRegions(countryCode);
    this.#missingChoices.report("regions", error, () => this._loadRegions(countryCode));
    if (data) {
      this._regions = data;
    }

    this._isLoadingRegions = false;
  }

  private _getExistingCountryMap(): Map<string, ServiceRegionDto> {
    const map = new Map<string, ServiceRegionDto>();
    for (const region of this.data?.existingRegions ?? []) {
      if (!region.regionCode) {
        map.set(region.countryCode.toUpperCase(), region);
      }
    }
    return map;
  }

  private _getFilteredCountries(): CountryInfo[] {
    const query = this._countrySearch.trim().toLowerCase();
    if (!query) {
      return this._countries;
    }
    return this._countries.filter(
      (c) => c.name.toLowerCase().includes(query) || c.code.toLowerCase().includes(query),
    );
  }

  // uui-select options (edit mode)
  private _getCountryOptions(): SelectOption[] {
    const options: SelectOption[] = [
      {
        name: localizeTerm(this, "merchelloShipping_selectCountry", "Select country..."),
        value: "",
        selected: !this._countryCode,
      },
      {
        name: localizeTerm(this, "merchelloWarehouses_worldwideAllCountries", "* Worldwide (All Countries)"),
        value: "*",
        selected: this._countryCode === "*",
      },
      ...this._countries.map((c) => ({
        name: `${c.name} (${c.code})`,
        value: c.code,
        selected: c.code.toUpperCase() === this._countryCode.toUpperCase(),
      })),
    ];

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

  private _getRegionOptions(): SelectOption[] {
    if (this._isLoadingRegions) {
      return [
        {
          name: localizeTerm(this, "merchelloCommon_loading", "Loading..."),
          value: "",
          selected: true,
        },
      ];
    }

    const options: SelectOption[] = [
      {
        name: localizeTerm(this, "merchelloWarehouses_allRegionsEntireCountry", "All regions (entire country)"),
        value: "",
        selected: !this._regionCode,
      },
    ];

    return [
      ...options,
      ...this._regions.map((r) => ({
        name: r.name,
        value: r.regionCode,
        selected: r.regionCode.toUpperCase() === this._regionCode.toUpperCase(),
      })),
    ];
  }

  private _handleCountryChange(e: Event): void {
    const value = (e.target as HTMLSelectElement).value.toUpperCase();
    this._countryCode = value;
    this._regionCode = "";
    if (value && value !== "*") {
      this._loadRegions(value);
    } else {
      this._regions = [];
    }
  }

  private _handleStateChange(e: Event): void {
    this._regionCode = (e.target as HTMLSelectElement).value;
  }

  private _toggleCountrySelection(code: string, checked: boolean): void {
    const normalized = code.toUpperCase();
    const next = checked
      ? Array.from(new Set([...this._selectedCountryCodes, normalized]))
      : this._selectedCountryCodes.filter((c) => c !== normalized);
    this._applySelectedCountries(next);
  }

  private _applySelectedCountries(nextCodes: string[]): void {
    this._selectedCountryCodes = nextCodes;
    this._errors = {};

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
    }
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

  private _clearSelection(): void {
    this._applySelectedCountries([]);
  }

  private _validate(): boolean {
    const errors: Record<string, string> = {};

    if (this._isEditing) {
      if (!this._countryCode) {
        errors.country = localizeTerm(this, "merchelloWarehouses_pleaseSelectCountry", "Please select a country");
      }

      const existingRegions = this.data?.existingRegions ?? [];
      const normalizedCountry = this._countryCode.toUpperCase();
      const normalizedRegion = normalizedCountry === "*" ? "" : (this._regionCode || "").toUpperCase();
      const isDuplicate = existingRegions.some(
        (r) =>
          r.countryCode.toUpperCase() === normalizedCountry &&
          (r.regionCode || "").toUpperCase() === normalizedRegion &&
          r.id !== this.data?.region?.id,
      );

      if (isDuplicate) {
        errors.duplicate = localizeTerm(
          this,
          "merchelloWarehouses_duplicateRegion",
          "This region already exists for this warehouse",
        );
      }
    } else if (this._selectedCountryCodes.length === 0) {
      errors.country = localizeTerm(
        this,
        "merchelloWarehouses_pleaseSelectAtLeastOneCountry",
        "Please select at least one country",
      );
    }

    this._errors = errors;
    return Object.keys(errors).length === 0;
  }

  private async _handleSave(): Promise<void> {
    if (!this._validate()) return;

    this._isSaving = true;

    const warehouseId = this.data?.warehouseId;
    if (!warehouseId) {
      this._errors = {
        general: localizeTerm(this, "merchelloWarehouses_warehouseIdMissing", "Warehouse ID is missing"),
      };
      this._isSaving = false;
      return;
    }

    if (this._isEditing && this.data?.region?.id) {
      const regionData = {
        countryCode: this._countryCode.toUpperCase(),
        regionCode: this._countryCode === "*" ? undefined : this._regionCode || undefined,
        isExcluded: this._isExcluded,
      };

      const result = await MerchelloApi.updateServiceRegion(warehouseId, this.data.region.id, regionData);
      this._isSaving = false;

      if (result.error) {
        this._errors = { general: result.error.message };
        return;
      }

      this.value = {
        isSaved: true,
        region: result.data,
      };
      this.modalContext?.submit();
      return;
    }

    // Add mode: single region or atomic multi-country batch
    if (this._selectedCountryCodes.length === 1 && !this._updateExisting) {
      const singleCountry = this._selectedCountryCodes[0];
      const result = await MerchelloApi.addServiceRegion(warehouseId, {
        countryCode: singleCountry,
        regionCode: singleCountry === "*" ? undefined : this._regionCode || undefined,
        isExcluded: this._isExcluded,
      });
      this._isSaving = false;

      if (result.error) {
        this._errors = { general: result.error.message };
        return;
      }

      this.value = {
        isSaved: true,
        region: result.data,
      };
      this.modalContext?.submit();
      return;
    }

    const batchResult = await MerchelloApi.addServiceRegionsBatch(warehouseId, {
      countryCodes: this._selectedCountryCodes,
      regionCode:
        this._selectedCountryCodes.length === 1 && this._selectedCountryCodes[0] !== "*"
          ? this._regionCode || undefined
          : undefined,
      isExcluded: this._isExcluded,
      updateExisting: this._updateExisting,
    });
    this._isSaving = false;

    if (batchResult.error) {
      this._errors = { general: batchResult.error.message };
      return;
    }

    if (batchResult.data) {
      this.#notificationContext?.peek("positive", {
        data: {
          headline: localizeTerm(this, "merchelloStatus_success", "Success"),
          message: localizeTerm(
            this,
            "merchelloWarehouses_regionsBatchSavedSummary",
            "%0% added, %1% updated, %2% skipped",
            batchResult.data.createdCount,
            batchResult.data.updatedCount,
            batchResult.data.skippedCount,
          ),
        },
      });
    }

    this.value = {
      isSaved: true,
      regions: batchResult.data?.regions,
    };
    this.modalContext?.submit();
  }

  private _handleCancel(): void {
    this.modalContext?.reject();
  }

  private _renderMultiCountryPicker(): unknown {
    if (this._isLoadingCountries) {
      return html`<div class="loader-wrap"><uui-loader></uui-loader></div>`;
    }

    const availableSet = new Set(this._countries.map((c) => c.code.toUpperCase()));
    const existingMap = this._getExistingCountryMap();
    const filteredCountries = this._getFilteredCountries();
    const showWorldwide =
      !this._countrySearch.trim() ||
      "worldwide all countries *".includes(this._countrySearch.trim().toLowerCase());
    const hasSelectedExisting = this._selectedCountryCodes.some((code) => existingMap.has(code));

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
          ${showWorldwide
            ? html`
                <div class="country-item worldwide-item ${this._selectedCountryCodes.includes("*") ? "selected" : ""}">
                  <uui-checkbox
                    data-country-code="*"
                    label=${localizeTerm(this, "merchelloWarehouses_worldwideAllCountries", "* Worldwide (All Countries)")}
                    .checked=${this._selectedCountryCodes.includes("*")}
                    @change=${(e: Event) => this._toggleCountrySelection("*", (e.target as HTMLInputElement).checked)}
                  ></uui-checkbox>
                  ${existingMap.has("*")
                    ? html`
                        <uui-tag
                          look="secondary"
                          color=${existingMap.get("*")!.isExcluded ? "danger" : "positive"}>
                          ${existingMap.get("*")!.isExcluded
                            ? localizeTerm(this, "merchelloWarehouses_exclude", "Exclude")
                            : localizeTerm(this, "merchelloWarehouses_include", "Include")}
                        </uui-tag>
                      `
                    : nothing}
                </div>
              `
            : nothing}
          ${filteredCountries.length === 0 && !showWorldwide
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
                          <uui-tag look="secondary" color=${existing.isExcluded ? "danger" : "positive"}>
                            ${existing.isExcluded
                              ? localizeTerm(this, "merchelloWarehouses_exclude", "Exclude")
                              : localizeTerm(this, "merchelloWarehouses_include", "Include")}
                          </uui-tag>
                        `
                      : nothing}
                  </div>
                `;
              })}
        </div>

        ${hasSelectedExisting
          ? html`
              <div class="update-existing-row">
                <uui-checkbox
                  label=${localizeTerm(this, "merchelloWarehouses_updateExistingRegions", "Update existing region rules")}
                  .checked=${this._updateExisting}
                  @change=${(e: Event) => (this._updateExisting = (e.target as HTMLInputElement).checked)}
                ></uui-checkbox>
                <span class="update-existing-hint">
                  ${localizeTerm(
                    this,
                    "merchelloWarehouses_updateExistingRegionsHint",
                    "Change the Include/Exclude mode on matching countries that already exist",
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
    const headline = isEditing
      ? localizeTerm(this, "merchelloWarehouses_editServiceRegion", "Edit Service Region")
      : localizeTerm(this, "merchelloWarehouses_addServiceRegion", "Add Service Region");
    const saveLabel = isEditing
      ? localizeTerm(this, "merchelloCommon_save", "Save")
      : this._selectedCountryCodes.length > 1
        ? `${localizeTerm(this, "merchelloWarehouses_addRegions", "Add Regions")} (${this._selectedCountryCodes.length})`
        : localizeTerm(this, "merchelloWarehouses_addRegion", "Add Region");
    const singleSelectedCountry = isEditing
      ? this._countryCode
      : this._selectedCountryCodes.length === 1
        ? this._selectedCountryCodes[0]
        : "";
    const showRegionSelector = !!singleSelectedCountry && singleSelectedCountry !== "*";
    const hasRegions = this._regions.length > 0 || this._isLoadingRegions;

    return html`
      <umb-body-layout headline=${headline}>
        <div id="main">
          ${this.#missingChoices.render()}

          <!-- Info section -->
          <div class="info-box">
            <uui-icon name="icon-globe"></uui-icon>
            <div>
              <strong>${localizeTerm(this, "merchelloWarehouses_serviceRegion", "Service Region")}</strong>
              <p>${localizeTerm(this, "merchelloWarehouses_serviceRegionInfo", "Define where this warehouse can ship to. Include regions you service, or exclude specific areas from a broader region.")}</p>
            </div>
          </div>

          ${this._errors.general
            ? html`
                <div class="error-banner" role="alert">
                  <uui-icon name="icon-alert"></uui-icon>
                  <span>${this._errors.general}</span>
                </div>
              `
            : nothing}
          ${this._errors.duplicate
            ? html`
                <div class="error-banner" role="alert">
                  <uui-icon name="icon-alert"></uui-icon>
                  <span>${this._errors.duplicate}</span>
                </div>
              `
            : nothing}
          ${this._errors.country
            ? html`
                <div class="error-banner" role="alert">
                  <uui-icon name="icon-alert"></uui-icon>
                  <span>${this._errors.country}</span>
                </div>
              `
            : nothing}

          <uui-box>
            ${isEditing
              ? html`
                  <umb-property-layout
                    label=${localizeTerm(this, "merchelloCommon_country", "Country")}
                    description=${localizeTerm(this, "merchelloWarehouses_selectRegionCountryDescription", "Select the country this region applies to")}
                    ?mandatory=${true}
                    ?invalid=${!!this._errors.country}>
                    <uui-select
                      slot="editor"
                      label=${localizeTerm(this, "merchelloCommon_country", "Country")}
                      .options=${this._getCountryOptions()}
                      @change=${this._handleCountryChange}>
                    </uui-select>
                  </umb-property-layout>
                `
              : this._renderMultiCountryPicker()}

            ${showRegionSelector
              ? html`
                  <umb-property-layout
                    label=${localizeTerm(this, "merchelloCommon_region", "County / State")}
                    description=${this._regions.length === 0 && singleSelectedCountry && !this._isLoadingRegions
                      ? localizeTerm(this, "merchelloWarehouses_noSubdivisionsHint", "No subdivisions available – rule applies to entire country")
                      : localizeTerm(this, "merchelloWarehouses_leaveAllRegionsHint", "Leave as 'All regions' to apply to entire country")}>
                    <uui-select
                      slot="editor"
                      label=${localizeTerm(this, "merchelloCommon_region", "County / State")}
                      .options=${this._getRegionOptions()}
                      ?disabled=${!singleSelectedCountry || (!hasRegions && !this._isLoadingRegions)}
                      @change=${this._handleStateChange}>
                    </uui-select>
                  </umb-property-layout>
                `
              : nothing}
          </uui-box>

          <uui-box headline=${localizeTerm(this, "merchelloWarehouses_shippingMode", "Shipping Mode")}>
            <div class="mode-cards">
              <button
                type="button"
                class="mode-card ${!this._isExcluded ? "active" : ""}"
                aria-pressed=${!this._isExcluded}
                @click=${() => (this._isExcluded = false)}>
                <div class="mode-icon include">
                  <uui-icon name="icon-check"></uui-icon>
                </div>
                <div class="mode-content">
                  <strong>${localizeTerm(this, "merchelloWarehouses_include", "Include")}</strong>
                  <span>${localizeTerm(this, "merchelloWarehouses_includeDescription", "Ship to this region")}</span>
                </div>
              </button>
              <button
                type="button"
                class="mode-card ${this._isExcluded ? "active" : ""}"
                aria-pressed=${this._isExcluded}
                @click=${() => (this._isExcluded = true)}>
                <div class="mode-icon exclude">
                  <uui-icon name="icon-block"></uui-icon>
                </div>
                <div class="mode-content">
                  <strong>${localizeTerm(this, "merchelloWarehouses_exclude", "Exclude")}</strong>
                  <span>${localizeTerm(this, "merchelloWarehouses_excludeDescription", "Don't ship here")}</span>
                </div>
              </button>
            </div>
            ${this._isExcluded
              ? html`
                  <div class="mode-hint warning">
                    <uui-icon name="icon-alert"></uui-icon>
                    <span>${localizeTerm(this, "merchelloWarehouses_excludeModeHint", "Orders to this region won't be fulfilled from this warehouse")}</span>
                  </div>
                `
              : html`
                  <div class="mode-hint success">
                    <uui-icon name="icon-check"></uui-icon>
                    <span>${localizeTerm(this, "merchelloWarehouses_includeModeHint", "Orders to this region can be fulfilled from this warehouse")}</span>
                  </div>
                `}
          </uui-box>
        </div>

        <uui-button
          slot="actions"
          label=${localizeTerm(this, "merchelloCommon_cancel", "Cancel")}
          look="secondary"
          @click=${this._handleCancel}>
          ${localizeTerm(this, "merchelloCommon_cancel", "Cancel")}
        </uui-button>
        <uui-button
          slot="actions"
          label=${saveLabel}
          look="primary"
          color="positive"
          ?disabled=${this._isSaving || (!isEditing && this._selectedCountryCodes.length === 0)}
          @click=${this._handleSave}>
          ${this._isSaving ? localizeTerm(this, "merchelloCommon_saving", "Saving...") : saveLabel}
        </uui-button>
      </umb-body-layout>
    `;
  }

  static override readonly styles = [
    modalLayoutStyles,
    badgeStyles,
    css`
      :host {
        display: block;
      }

      #main {
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-5);
      }

      .loader-wrap {
        display: flex;
        justify-content: center;
        padding: var(--uui-size-space-4);
      }

      /* Info box */
      .info-box {
        display: flex;
        gap: var(--uui-size-space-3);
        padding: var(--uui-size-space-4);
        background: linear-gradient(135deg, var(--uui-color-surface-alt) 0%, var(--uui-color-surface) 100%);
        border: 1px solid var(--uui-color-border);
        border-inline-start: 4px solid var(--uui-color-interactive);
        border-radius: var(--uui-border-radius);
      }

      .info-box > uui-icon {
        flex-shrink: 0;
        font-size: 1.25rem;
        color: var(--uui-color-interactive);
      }

      .info-box strong {
        display: block;
        margin-bottom: var(--uui-size-space-1);
        font-size: 0.875rem;
      }

      .info-box p {
        margin: 0;
        font-size: 0.8125rem;
        color: var(--uui-color-text-alt);
        line-height: 1.5;
      }

      /* Multi-country picker */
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

      /* Property layout in uui-box */
      uui-box umb-property-layout {
        --umb-property-layout-label-width: 140px;
      }

      uui-box umb-property-layout:first-child {
        padding-top: 0;
      }

      uui-box umb-property-layout:last-child {
        padding-bottom: 0;
      }

      uui-box umb-property-layout uui-select {
        width: 100%;
      }

      .mode-cards {
        display: grid;
        grid-template-columns: 1fr 1fr;
        gap: var(--uui-size-space-3);
      }

      .mode-card {
        display: flex;
        gap: var(--uui-size-space-3);
        width: 100%;
        padding: var(--uui-size-space-4);
        background: var(--uui-color-surface);
        border: 2px solid var(--uui-color-border);
        border-radius: var(--uui-border-radius);
        cursor: pointer;
        transition: all 0.15s ease;
        text-align: start;
        font: inherit;
        color: inherit;
      }

      .mode-card:hover {
        border-color: var(--uui-color-border-emphasis);
      }

      .mode-card:focus-visible {
        outline: 2px solid var(--uui-color-interactive);
        outline-offset: 2px;
      }

      .mode-card.active {
        border-color: var(--uui-color-interactive);
        background: var(--uui-color-surface-emphasis);
      }

      .mode-icon {
        display: flex;
        align-items: center;
        justify-content: center;
        width: 32px;
        height: 32px;
        border-radius: 50%;
        font-size: 1rem;
      }

      .mode-icon.include {
        background: var(--uui-color-positive-standalone);
        color: var(--uui-color-positive-contrast);
      }

      .mode-icon.exclude {
        background: var(--uui-color-danger-standalone);
        color: var(--uui-color-danger-contrast);
      }

      .mode-content {
        display: flex;
        flex-direction: column;
        gap: 2px;
      }

      .mode-content strong {
        font-size: 0.875rem;
      }

      .mode-content span {
        font-size: 0.75rem;
        color: var(--uui-color-text-alt);
      }

      .mode-hint {
        display: flex;
        align-items: center;
        gap: var(--uui-size-space-2);
        font-size: 0.8125rem;
        padding: var(--uui-size-space-3);
        border-radius: var(--uui-border-radius);
        margin-top: var(--uui-size-space-3);
      }

      .mode-hint.success {
        background: var(--uui-color-positive-standalone);
        color: var(--uui-color-positive-contrast);
      }

      .mode-hint.warning {
        background: color-mix(in srgb, var(--uui-color-warning) 14%, var(--uui-color-surface));
        color: var(--uui-color-text);
        border: 1px solid var(--merchello-color-warning-status-background, #8a6500);
        border-inline-start: 4px solid var(--merchello-color-warning-status-background, #8a6500);
      }

      .mode-hint.warning uui-icon {
        color: var(--merchello-color-warning-status-background, #8a6500);
        flex-shrink: 0;
      }

      .error-banner {
        display: flex;
        align-items: center;
        gap: var(--uui-size-space-2);
        padding: var(--uui-size-space-3);
        background: var(--uui-color-danger-standalone);
        color: var(--uui-color-danger-contrast);
        border-radius: var(--uui-border-radius);
      }
    `,
  ];
}

export default MerchelloServiceRegionModalElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-service-region-modal": MerchelloServiceRegionModalElement;
  }
}
