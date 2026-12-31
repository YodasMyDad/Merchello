import { html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { umbFocus } from "@umbraco-cms/backoffice/lit-element";
import { UmbModalBaseElement } from "@umbraco-cms/backoffice/modal";
import type {
  CustomerAddressModalData,
  CustomerAddressModalValue,
} from "@customers/modals/customer-address-modal.token.js";
import type { CountryInfo, SubdivisionInfo } from "@warehouses/types/warehouses.types.js";
import type { SelectOption } from "@shared/types/index.js";
import { MerchelloApi } from "@api/merchello-api.js";
import { MerchelloMissingChoicesController } from "@shared/controllers/missing-choices.controller.js";
import { modalLayoutStyles } from "@shared/styles/modal-layout.styles.js";
import { localizeTerm } from "@localization/utils/localize.js";

const ADDRESS_FORM_ID = "MerchelloCustomerAddressForm";

const POSTAL_CODE_OPTIONAL_COUNTRIES = new Set([
  "AE", "AG", "AO", "AW", "BF", "BI", "BJ", "BO", "BQ", "BS", "BW", "BZ",
  "CD", "CF", "CG", "CI", "CM", "CW", "DJ", "DM", "ER", "FJ", "GA", "GD",
  "GH", "GM", "GQ", "GY", "HK", "IE", "JM", "KI", "KM", "KN", "KP", "KW",
  "LC", "LY", "ML", "MO", "MR", "MS", "MU", "MW", "NR", "NU", "PA", "QA",
  "RW", "SB", "SC", "SL", "SO", "SR", "ST", "SX", "SY", "TD", "TG", "TK",
  "TL", "TO", "TT", "TV", "UG", "VU", "YE", "ZW",
]);

@customElement("merchello-customer-address-modal")
export class MerchelloCustomerAddressModalElement extends UmbModalBaseElement<
  CustomerAddressModalData,
  CustomerAddressModalValue
> {
  @state() private _label = "";
  @state() private _addressType = 3;
  @state() private _isDefault = false;
  @state() private _name = "";
  @state() private _company = "";
  @state() private _addressOne = "";
  @state() private _addressTwo = "";
  @state() private _townCity = "";
  @state() private _countyState = "";
  @state() private _regionCode = "";
  @state() private _postalCode = "";
  @state() private _country = "";
  @state() private _countryCode = "";
  @state() private _phone = "";
  @state() private _countries: CountryInfo[] = [];
  @state() private _regions: SubdivisionInfo[] = [];
  @state() private _isSaving = false;
  @state() private _errorMessage: string | null = null;

  #isConnected = false;
  #regionsRequestId = 0;
  #missingChoices = new MerchelloMissingChoicesController(this);
  #regionsCache = new Map<string, SubdivisionInfo[]>();

  override connectedCallback(): void {
    super.connectedCallback();
    this.#isConnected = true;

    const existing = this.data?.address;
    if (existing) {
      this._label = existing.label ?? "";
      this._addressType = existing.addressType ?? 3;
      this._isDefault = Boolean(existing.isDefault);
      this._name = existing.name ?? "";
      this._company = existing.company ?? "";
      this._addressOne = existing.addressOne ?? "";
      this._addressTwo = existing.addressTwo ?? "";
      this._townCity = existing.townCity ?? "";
      this._countyState = existing.countyState ?? "";
      this._regionCode = existing.regionCode ?? "";
      this._postalCode = existing.postalCode ?? "";
      this._country = existing.country ?? "";
      this._countryCode = existing.countryCode ?? "";
      this._phone = existing.phone ?? "";
    } else {
      this._name = this.data?.defaultName ?? "";
      this._phone = this.data?.defaultPhone ?? "";
    }

    void this._loadCountries();
    if (this._countryCode) {
      void this._loadRegions(this._countryCode);
    }
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    this.#isConnected = false;
  }

  private get _isEditMode(): boolean {
    return Boolean(this.data?.address?.id);
  }

  private _isPostalCodeOptional(countryCode: string): boolean {
    const normalized = countryCode.trim().toUpperCase();
    return Boolean(normalized) && POSTAL_CODE_OPTIONAL_COUNTRIES.has(normalized);
  }

  private async _loadCountries(): Promise<void> {
    if (typeof MerchelloApi.getLocalityCountries !== "function") return;
    const { data, error } = await MerchelloApi.getLocalityCountries();
    if (!this.#isConnected) return;
    this.#missingChoices.report("countries", error, () => this._loadCountries());
    if (!data) return;
    this._countries = data;
  }

  private async _loadRegions(countryCode: string): Promise<void> {
    const code = countryCode.trim().toUpperCase();
    const requestId = ++this.#regionsRequestId;
    this.#missingChoices.clear("regions");
    if (!code || typeof MerchelloApi.getLocalityRegions !== "function") {
      this._regions = [];
      return;
    }

    const cached = this.#regionsCache.get(code);
    if (cached) {
      this._regions = cached;
      return;
    }

    const { data, error } = await MerchelloApi.getLocalityRegions(code);
    if (!this.#isConnected || requestId !== this.#regionsRequestId) return;
    this.#missingChoices.report("regions", error, () => this._loadRegions(code));
    const regions = data ?? [];
    if (data) this.#regionsCache.set(code, data);
    this._regions = regions;
  }

  private _handleCountryChange(countryCode: string): void {
    const normalized = countryCode.trim().toUpperCase();
    const match = this._countries.find((c) => c.code.toUpperCase() === normalized);
    this._countryCode = normalized;
    this._country = match?.name ?? normalized;
    this._regionCode = "";
    this._countyState = "";
    this._errorMessage = null;
    void this._loadRegions(normalized);
  }

  private _handleRegionChange(regionCode: string): void {
    const match = this._regions.find((r) => r.regionCode === regionCode);
    this._regionCode = regionCode;
    this._countyState = match?.name ?? regionCode;
    this._errorMessage = null;
  }

  private _handleCancel(): void {
    this.modalContext?.reject();
  }

  private async _handleSubmit(e: Event): Promise<void> {
    e.preventDefault();
    const customerId = this.data?.customerId;
    if (!customerId || this._isSaving) return;

    const countryCode = this._countryCode.trim().toUpperCase();
    const postalOptional = this._isPostalCodeOptional(countryCode);
    if (
      !this._name.trim() ||
      !this._addressOne.trim() ||
      !this._townCity.trim() ||
      !countryCode ||
      (!postalOptional && !this._postalCode.trim())
    ) {
      this._errorMessage = postalOptional
        ? localizeTerm(
            this,
            "merchelloCustomers_addressRequiredFieldsNoPostalError",
            "Name, street address, town/city, and country are required.",
          )
        : localizeTerm(
            this,
            "merchelloCustomers_addressRequiredFieldsError",
            "Name, street address, town/city, postcode, and country are required.",
          );
      return;
    }

    const matchedCountry = this._countries.find((c) => c.code.toUpperCase() === countryCode)?.name;
    const existingId = this.data?.address?.id;
    const payload = existingId
      ? {
          label: this._label.trim(),
          addressType: this._addressType,
          isDefault: this._isDefault,
          name: this._name.trim(),
          company: this._company.trim(),
          addressOne: this._addressOne.trim(),
          addressTwo: this._addressTwo.trim(),
          townCity: this._townCity.trim(),
          countyState: this._countyState.trim(),
          regionCode: this._regionCode.trim().toUpperCase(),
          postalCode: this._postalCode.trim(),
          country: this._country.trim() || matchedCountry || countryCode,
          countryCode,
          phone: this._phone.trim(),
        }
      : {
          label: this._label.trim() || null,
          addressType: this._addressType,
          isDefault: this._isDefault,
          name: this._name.trim(),
          company: this._company.trim() || null,
          addressOne: this._addressOne.trim(),
          addressTwo: this._addressTwo.trim() || null,
          townCity: this._townCity.trim(),
          countyState: this._countyState.trim() || null,
          regionCode: this._regionCode.trim().toUpperCase() || null,
          postalCode: this._postalCode.trim(),
          country: this._country.trim() || matchedCountry || countryCode,
          countryCode,
          phone: this._phone.trim() || null,
        };

    this._isSaving = true;
    this._errorMessage = null;
    try {
      const { error } = existingId
        ? await MerchelloApi.updateCustomerAddress(customerId, existingId, payload)
        : await MerchelloApi.createCustomerAddress(customerId, payload);
      if (!this.#isConnected) return;
      if (error) {
        this._errorMessage = error.message;
        return;
      }

      this.value = {
        isSaved: true,
        isCreated: !existingId,
        isUpdated: Boolean(existingId),
      };
      this.modalContext?.submit();
    } finally {
      if (this.#isConnected) {
        this._isSaving = false;
      }
    }
  }

  override render() {
    const headline = this._isEditMode
      ? localizeTerm(this, "merchelloCustomers_editAddress", "Edit address")
      : localizeTerm(this, "merchelloCustomers_addAddress", "Add address");

    const countryOptions: SelectOption[] = [
      {
        name: localizeTerm(this, "merchelloCustomers_selectCountry", "Select country"),
        value: "",
        selected: !this._countryCode,
      },
      ...this._countries.map((c) => ({
        name: `${c.name} (${c.code})`,
        value: c.code,
        selected: c.code.toUpperCase() === this._countryCode.toUpperCase(),
      })),
    ];

    const regionOptions: SelectOption[] = [
      {
        name: localizeTerm(this, "merchelloCustomers_selectRegion", "Select county / state"),
        value: "",
        selected: !this._regionCode,
      },
      ...this._regions.map((r) => ({
        name: r.name,
        value: r.regionCode,
        selected: r.regionCode === this._regionCode,
      })),
    ];

    return html`
      <umb-body-layout headline=${headline}>
        <form id=${ADDRESS_FORM_ID} class="address-form" @submit=${this._handleSubmit} novalidate>
          ${this.#missingChoices.render()}
          ${this._errorMessage
            ? html`
                <div class="error-banner" role="alert">
                  <uui-icon name="icon-alert"></uui-icon>
                  <span>${this._errorMessage}</span>
                </div>
              `
            : nothing}

          <uui-box headline=${localizeTerm(this, "merchelloCustomers_addressDetails", "Address details")}>
            <div class="form-grid-2">
              <uui-form-layout-item>
                <uui-label slot="label" for="cam-label">
                  ${localizeTerm(this, "merchelloCustomers_addressLabel", "Label")}
                </uui-label>
                <uui-input
                  id="cam-label"
                  ${umbFocus()}
                  label=${localizeTerm(this, "merchelloCustomers_addressLabel", "Label")}
                  .value=${this._label}
                  placeholder=${localizeTerm(this, "merchelloCustomers_addressLabelPlaceholder", "e.g., Home, Head Office")}
                  @input=${(e: Event) => {
                    this._label = (e.target as HTMLInputElement).value;
                    this._errorMessage = null;
                  }}>
                </uui-input>
              </uui-form-layout-item>

              <uui-form-layout-item>
                <uui-label slot="label" for="cam-type">
                  ${localizeTerm(this, "merchelloCustomers_addressType", "Address type")}
                </uui-label>
                <uui-select
                  id="cam-type"
                  label=${localizeTerm(this, "merchelloCustomers_addressType", "Address type")}
                  .options=${[
                    { name: localizeTerm(this, "merchelloCustomers_addressTypeBilling", "Billing"), value: "1", selected: this._addressType === 1 },
                    { name: localizeTerm(this, "merchelloCustomers_addressTypeShipping", "Shipping"), value: "2", selected: this._addressType === 2 },
                    { name: localizeTerm(this, "merchelloCustomers_addressTypeBoth", "Billing & shipping"), value: "3", selected: this._addressType === 3 },
                  ]}
                  @change=${(e: Event) => {
                    this._addressType = Number((e.target as HTMLSelectElement).value) || 3;
                  }}>
                </uui-select>
              </uui-form-layout-item>

              <uui-form-layout-item>
                <uui-label slot="label" for="cam-name" required>
                  ${localizeTerm(this, "merchelloCommon_name", "Name")}
                </uui-label>
                <uui-input
                  id="cam-name"
                  required
                  label=${localizeTerm(this, "merchelloCommon_name", "Name")}
                  .value=${this._name}
                  @input=${(e: Event) => {
                    this._name = (e.target as HTMLInputElement).value;
                    this._errorMessage = null;
                  }}>
                </uui-input>
              </uui-form-layout-item>

              <uui-form-layout-item>
                <uui-label slot="label" for="cam-company">
                  ${localizeTerm(this, "merchelloCustomers_company", "Company")}
                </uui-label>
                <uui-input
                  id="cam-company"
                  label=${localizeTerm(this, "merchelloCustomers_company", "Company")}
                  .value=${this._company}
                  @input=${(e: Event) => {
                    this._company = (e.target as HTMLInputElement).value;
                  }}>
                </uui-input>
              </uui-form-layout-item>

              <uui-form-layout-item class="span-2">
                <uui-label slot="label" for="cam-line1" required>
                  ${localizeTerm(this, "merchelloCustomers_addressLine1", "Address line 1")}
                </uui-label>
                <uui-input
                  id="cam-line1"
                  required
                  label=${localizeTerm(this, "merchelloCustomers_addressLine1", "Address line 1")}
                  .value=${this._addressOne}
                  @input=${(e: Event) => {
                    this._addressOne = (e.target as HTMLInputElement).value;
                    this._errorMessage = null;
                  }}>
                </uui-input>
              </uui-form-layout-item>

              <uui-form-layout-item class="span-2">
                <uui-label slot="label" for="cam-line2">
                  ${localizeTerm(this, "merchelloCustomers_addressLine2", "Address line 2")}
                </uui-label>
                <uui-input
                  id="cam-line2"
                  label=${localizeTerm(this, "merchelloCustomers_addressLine2", "Address line 2")}
                  .value=${this._addressTwo}
                  @input=${(e: Event) => {
                    this._addressTwo = (e.target as HTMLInputElement).value;
                  }}>
                </uui-input>
              </uui-form-layout-item>

              <uui-form-layout-item>
                <uui-label slot="label" for="cam-city" required>
                  ${localizeTerm(this, "merchelloCommon_city", "Town / City")}
                </uui-label>
                <uui-input
                  id="cam-city"
                  required
                  label=${localizeTerm(this, "merchelloCommon_city", "Town / City")}
                  .value=${this._townCity}
                  @input=${(e: Event) => {
                    this._townCity = (e.target as HTMLInputElement).value;
                    this._errorMessage = null;
                  }}>
                </uui-input>
              </uui-form-layout-item>

              <uui-form-layout-item>
                <uui-label slot="label" for="cam-postal" ?required=${!this._isPostalCodeOptional(this._countryCode)}>
                  ${localizeTerm(this, "merchelloCustomers_postalCode", "Postcode / ZIP code")}
                </uui-label>
                <uui-input
                  id="cam-postal"
                  ?required=${!this._isPostalCodeOptional(this._countryCode)}
                  label=${localizeTerm(this, "merchelloCustomers_postalCode", "Postcode / ZIP code")}
                  .value=${this._postalCode}
                  @input=${(e: Event) => {
                    this._postalCode = (e.target as HTMLInputElement).value;
                    this._errorMessage = null;
                  }}>
                </uui-input>
              </uui-form-layout-item>

              <uui-form-layout-item>
                <uui-label slot="label" for="cam-country" required>
                  ${localizeTerm(this, "merchelloCommon_country", "Country")}
                </uui-label>
                <uui-select
                  id="cam-country"
                  label=${localizeTerm(this, "merchelloCommon_country", "Country")}
                  .options=${countryOptions}
                  @change=${(e: Event) => this._handleCountryChange((e.target as HTMLSelectElement).value)}>
                </uui-select>
              </uui-form-layout-item>

              <uui-form-layout-item>
                <uui-label slot="label" for="cam-region">
                  ${localizeTerm(this, "merchelloCustomers_selectRegion", "County / State")}
                </uui-label>
                ${this._regions.length > 0
                  ? html`
                      <uui-select
                        id="cam-region"
                        label=${localizeTerm(this, "merchelloCustomers_selectRegion", "County / State")}
                        .options=${regionOptions}
                        @change=${(e: Event) => this._handleRegionChange((e.target as HTMLSelectElement).value)}>
                      </uui-select>
                    `
                  : html`
                      <uui-input
                        id="cam-region"
                        label=${localizeTerm(this, "merchelloCustomers_selectRegion", "County / State")}
                        .value=${this._countyState}
                        @input=${(e: Event) => {
                          this._countyState = (e.target as HTMLInputElement).value;
                        }}>
                      </uui-input>
                    `}
              </uui-form-layout-item>

              <uui-form-layout-item>
                <uui-label slot="label" for="cam-phone">
                  ${localizeTerm(this, "merchelloCustomers_phoneNumber", "Phone number")}
                </uui-label>
                <uui-input
                  id="cam-phone"
                  label=${localizeTerm(this, "merchelloCustomers_phoneNumber", "Phone number")}
                  .value=${this._phone}
                  @input=${(e: Event) => {
                    this._phone = (e.target as HTMLInputElement).value;
                  }}>
                </uui-input>
              </uui-form-layout-item>

              <uui-form-layout-item class="checkbox-align">
                <uui-checkbox
                  label=${localizeTerm(this, "merchelloCustomers_setAsDefaultAddress", "Set as default address")}
                  .checked=${this._isDefault}
                  @change=${(e: Event) => {
                    this._isDefault = (e.target as HTMLInputElement).checked;
                  }}>
                  ${localizeTerm(this, "merchelloCustomers_setAsDefaultAddress", "Set as default address")}
                </uui-checkbox>
              </uui-form-layout-item>
            </div>
          </uui-box>
        </form>

        <uui-button
          slot="actions"
          look="secondary"
          label=${localizeTerm(this, "merchelloCommon_cancel", "Cancel")}
          ?disabled=${this._isSaving}
          @click=${this._handleCancel}>
          ${localizeTerm(this, "merchelloCommon_cancel", "Cancel")}
        </uui-button>
        <uui-button
          slot="actions"
          look="primary"
          color="positive"
          type="submit"
          form=${ADDRESS_FORM_ID}
          label=${localizeTerm(this, "merchelloCustomers_saveAddress", "Save address")}
          ?disabled=${this._isSaving}
          @click=${this._handleSubmit}>
          ${this._isSaving
            ? localizeTerm(this, "merchelloCommon_saving", "Saving...")
            : localizeTerm(this, "merchelloCustomers_saveAddress", "Save address")}
        </uui-button>
      </umb-body-layout>
    `;
  }

  static override readonly styles = [
    modalLayoutStyles,
    css`
      .address-form {
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-4);
      }

      .form-grid-2 {
        display: grid;
        grid-template-columns: repeat(2, minmax(0, 1fr));
        gap: var(--uui-size-space-3);
      }

      .span-2 {
        grid-column: 1 / -1;
      }

      @media (max-width: 600px) {
        .form-grid-2 {
          grid-template-columns: 1fr;
        }
      }

      uui-input,
      uui-select {
        width: 100%;
      }

      .checkbox-align {
        display: flex;
        align-items: flex-end;
        padding-bottom: var(--uui-size-space-1);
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

      .error-banner uui-icon {
        flex-shrink: 0;
      }
    `,
  ];
}

export default MerchelloCustomerAddressModalElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-customer-address-modal": MerchelloCustomerAddressModalElement;
  }
}
