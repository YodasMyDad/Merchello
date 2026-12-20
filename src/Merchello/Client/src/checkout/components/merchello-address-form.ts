import { html, nothing, type TemplateResult } from "lit";
import { customElement, property } from "lit/decorators.js";
import type { CheckoutEngine } from "../engine/checkout-engine.js";
import type { AddressDto } from "../types/checkout.types.js";
import { getPostalCodeLabel, getRegionLabel } from "../utils/formatting.js";
import { isPostalCodeRequired } from "../utils/validation.js";
import { renderSelectField, renderTextField, spinnerIcon } from "./form-fields.js";
import { LightDomElement } from "./light-dom-element.js";

@customElement("merchello-address-form")
export class MerchelloAddressFormElement extends LightDomElement {
  @property({ attribute: false })
  public engine!: CheckoutEngine;

  @property({ type: String })
  public addressType: "shipping" | "billing" = "shipping";

  @property({ type: Boolean })
  public requirePhone = false;

  private _lookupBlurTimer: number | null = null;

  public override disconnectedCallback(): void {
    super.disconnectedCallback();
    if (this._lookupBlurTimer !== null) {
      window.clearTimeout(this._lookupBlurTimer);
      this._lookupBlurTimer = null;
    }
  }

  private _scheduleLookupClose(prefix: "shipping" | "billing"): void {
    if (this._lookupBlurTimer !== null) {
      window.clearTimeout(this._lookupBlurTimer);
    }
    this._lookupBlurTimer = window.setTimeout(() => {
      this._lookupBlurTimer = null;
      this.engine.setAddressLookupOpen(prefix, false);
    }, 150);
  }

  private _isLookupSupported(countryCode: string): boolean {
    const cfg = this.engine.state.addressLookupConfig;
    if (!cfg?.isEnabled) return false;
    if (!cfg.supportedCountries || cfg.supportedCountries.length === 0) return true;
    return cfg.supportedCountries.some(
      (c) => c === "*" || c.toUpperCase() === countryCode.toUpperCase(),
    );
  }

  private _onFieldInput(field: keyof AddressDto, event: Event): void {
    const value = (event.target as HTMLInputElement | HTMLSelectElement).value;
    this.engine.updateAddressField(this.addressType, field, value);
  }

  private _onFieldBlur(field: keyof AddressDto): void {
    this.engine.validateAddressFieldOnBlur(this.addressType, field);
    void this.engine.captureCurrentAddresses();
  }

  private _onLookupKeydown(event: KeyboardEvent): void {
    const lookup = this.addressType === "shipping" ? this.engine.state.shippingLookup : this.engine.state.billingLookup;
    if (!lookup.isOpen || lookup.suggestions.length === 0) {
      return;
    }

    if (event.key === "ArrowDown") {
      event.preventDefault();
      this.engine.moveAddressLookupSelection(this.addressType, 1);
    } else if (event.key === "ArrowUp") {
      event.preventDefault();
      this.engine.moveAddressLookupSelection(this.addressType, -1);
    } else if (event.key === "Enter" && lookup.activeIndex >= 0) {
      event.preventDefault();
      const chosen = lookup.suggestions[lookup.activeIndex];
      if (chosen) {
        void this.engine.selectAddressSuggestion(this.addressType, chosen.id);
      }
    } else if (event.key === "Escape") {
      this.engine.setAddressLookupOpen(this.addressType, false);
    }
  }

  protected override render(): TemplateResult | typeof nothing {
    if (!this.engine) return nothing;

    const s = this.engine.state;
    const prefix = this.addressType;
    const addr = prefix === "shipping" ? s.shippingAddress : s.billingAddress;
    const countries = prefix === "shipping" ? s.shippingCountries : s.billingCountries;
    const regions = prefix === "shipping" ? s.shippingRegions : s.billingRegions;
    const isLoadingRegions = prefix === "shipping" ? s.isLoadingShippingRegions : s.isLoadingBillingRegions;
    const showLookup = this._isLookupSupported(addr.countryCode);

    const section = prefix === "shipping" ? "shipping" : "billing";
    const err = (field: string): string | undefined => s.errors[`${prefix}.${field}`];
    const translate = (k: string, fb: string, ...a: Array<string | number>): string => this.engine.t(k, fb, ...a);
    const optional = this.engine.t("checkout.optional", "optional");
    const regionLabel = getRegionLabel(addr.countryCode, translate);
    const postalLabel = getPostalCodeLabel(addr.countryCode, translate);

    return html`
      <div class="space-y-3">
        <!-- Country / Region first: it drives region lists, postal rules, address lookup and shipping rates -->
        ${renderSelectField({
          id: `${prefix}-country`,
          name: `${prefix}Country`,
          label: this.engine.t("checkout.countryRegion", "Country / Region"),
          value: addr.countryCode,
          autocomplete: `${section} country`,
          isRequired: true,
          error: err("countryCode"),
          onChange: (e: Event) => this._onFieldInput("countryCode", e),
          onBlur: () => this._onFieldBlur("countryCode"),
          options: html`
            <option value="">${this.engine.t("checkout.selectCountry", "Select country")}</option>
            ${countries.map(
              (c) => html`
                <option value=${c.code} ?selected=${c.code.toUpperCase() === addr.countryCode.toUpperCase()}>
                  ${c.name}
                </option>
              `,
            )}
          `,
        })}

        ${renderTextField({
          id: `${prefix}-name`,
          name: `${prefix}Name`,
          label: this.engine.t("checkout.fullName", "Full name"),
          value: addr.name,
          autocomplete: `${section} name`,
          autocapitalize: "words",
          spellcheck: false,
          enterkeyhint: "next",
          isRequired: true,
          error: err("name"),
          onInput: (e: Event) => this._onFieldInput("name", e),
          onBlur: () => this._onFieldBlur("name"),
        })}

        ${s.companyFieldMode !== "Hidden"
          ? renderTextField({
              id: `${prefix}-company`,
              name: `${prefix}Company`,
              label: this.engine.t("checkout.company", "Company"),
              optionalText: s.companyFieldMode === "Required" ? undefined : optional,
              isRequired: s.companyFieldMode === "Required",
              value: addr.company,
              autocomplete: `${section} organization`,
              autocapitalize: "words",
              enterkeyhint: "next",
              error: err("company"),
              onInput: (e: Event) => this._onFieldInput("company", e),
              onBlur: () => this._onFieldBlur("company"),
            })
          : nothing}

        ${showLookup ? this._renderLookup() : nothing}

        ${renderTextField({
          id: `${prefix}-address-one`,
          name: `${prefix}AddressOne`,
          label: this.engine.t("checkout.address", "Address"),
          value: addr.addressOne,
          autocomplete: `${section} address-line1`,
          autocapitalize: "words",
          spellcheck: false,
          enterkeyhint: "next",
          isRequired: true,
          error: err("addressOne"),
          onInput: (e: Event) => this._onFieldInput("addressOne", e),
          onBlur: () => this._onFieldBlur("addressOne"),
        })}

        ${s.showAddressTwoField
          ? renderTextField({
              id: `${prefix}-address-two`,
              name: `${prefix}AddressTwo`,
              label: this.engine.t("checkout.addressLine2", "Apartment, suite, etc."),
              optionalText: optional,
              value: addr.addressTwo,
              autocomplete: `${section} address-line2`,
              autocapitalize: "words",
              spellcheck: false,
              enterkeyhint: "next",
              onInput: (e: Event) => this._onFieldInput("addressTwo", e),
              onBlur: () => this._onFieldBlur("addressTwo"),
            })
          : nothing}

        <!-- City takes the full row on phones; region + postal code share the next row -->
        <div class="grid grid-cols-2 sm:grid-cols-3 gap-3">
          <div class="col-span-2 sm:col-span-1">
            ${renderTextField({
              id: `${prefix}-city`,
              name: `${prefix}City`,
              label: this.engine.t("checkout.city", "City"),
              value: addr.townCity,
              autocomplete: `${section} address-level2`,
              autocapitalize: "words",
              spellcheck: false,
              enterkeyhint: "next",
              isRequired: true,
              error: err("townCity"),
              onInput: (e: Event) => this._onFieldInput("townCity", e),
              onBlur: () => this._onFieldBlur("townCity"),
            })}
          </div>

          ${regions.length > 0
            ? renderSelectField({
                id: `${prefix}-region`,
                name: `${prefix}Region`,
                label: regionLabel,
                value: addr.regionCode,
                autocomplete: `${section} address-level1`,
                isRequired: true,
                isDisabled: isLoadingRegions,
                error: err("regionCode"),
                onChange: (e: Event) => this._onFieldInput("regionCode", e),
                onBlur: () => this._onFieldBlur("regionCode"),
                options: html`
                  <option value="">${this.engine.t("checkout.selectRegion", "Select {0}", regionLabel.toLowerCase())}</option>
                  ${regions.map(
                    (r) => html`
                      <option value=${r.regionCode} ?selected=${r.regionCode.toUpperCase() === addr.regionCode.toUpperCase()}>
                        ${r.name}
                      </option>
                    `,
                  )}
                `,
              })
            : renderTextField({
                id: `${prefix}-region`,
                name: `${prefix}Region`,
                label: regionLabel,
                optionalText: optional,
                value: addr.countyState,
                autocomplete: `${section} address-level1`,
                autocapitalize: "words",
                spellcheck: false,
                enterkeyhint: "next",
                error: err("regionCode"),
                onInput: (e: Event) => this._onFieldInput("countyState", e),
                onBlur: () => this._onFieldBlur("countyState"),
              })}

          ${renderTextField({
            id: `${prefix}-postal`,
            name: `${prefix}PostalCode`,
            label: postalLabel,
            optionalText: optional,
            value: addr.postalCode,
            autocomplete: `${section} postal-code`,
            autocapitalize: "characters",
            spellcheck: false,
            enterkeyhint: "next",
            isRequired: isPostalCodeRequired(addr.countryCode),
            error: err("postalCode"),
            onInput: (e: Event) => this._onFieldInput("postalCode", e),
            onBlur: () => this._onFieldBlur("postalCode"),
          })}
        </div>

        ${renderTextField({
          id: `${prefix}-phone`,
          name: `${prefix}Phone`,
          type: "tel",
          label: this.engine.t("checkout.phone", "Phone"),
          optionalText: this.engine.t("checkout.phoneOptionalDelivery", "optional, for delivery updates"),
          value: addr.phone,
          autocomplete: `${section} tel`,
          inputmode: "tel",
          enterkeyhint: "next",
          isRequired: this.requirePhone,
          error: err("phone"),
          onInput: (e: Event) => this._onFieldInput("phone", e),
          onBlur: () => this._onFieldBlur("phone"),
        })}
      </div>
    `;
  }

  /** Address lookup autocomplete (combobox) shown when a lookup provider supports the selected country. */
  private _renderLookup(): TemplateResult {
    const s = this.engine.state;
    const prefix = this.addressType;
    const lookup = prefix === "shipping" ? s.shippingLookup : s.billingLookup;
    const activeDescendantId =
      lookup.isOpen && lookup.activeIndex >= 0 ? `${prefix}-lookup-opt-${lookup.activeIndex}` : nothing;

    return html`
      <div class="relative">
        <div class="checkout-field">
          <input
            id="${prefix}-lookup"
            type="text"
            role="combobox"
            autocomplete="off"
            spellcheck="false"
            aria-autocomplete="list"
            aria-expanded=${lookup.isOpen ? "true" : "false"}
            aria-controls="${prefix}-lookup-list"
            aria-activedescendant=${activeDescendantId}
            aria-describedby=${lookup.error ? `${prefix}-lookup-hint` : nothing}
            .value=${lookup.query}
            @input=${(e: Event) => this.engine.onAddressLookupInput(prefix, (e.target as HTMLInputElement).value)}
            @keydown=${(e: KeyboardEvent) => this._onLookupKeydown(e)}
            @blur=${() => this._scheduleLookupClose(prefix)}
            placeholder=${this.engine.t("checkout.addressLookupPlaceholder", "Start typing your address or postcode...")}
            class="checkout-field-input checkout-field-input--trailing"
          />
          <label for="${prefix}-lookup" class="checkout-field-label">
            ${this.engine.t("checkout.addressSearch", "Address search")}
            (${this.engine.t("checkout.quickFill", "quick fill")})
          </label>
          <div class="checkout-field-trailing pe-1.5 text-gray-500" aria-hidden="true">
            ${lookup.isLoading
              ? spinnerIcon("h-4 w-4")
              : html`
                  <svg class="h-4 w-4" fill="none" stroke="currentColor" viewBox="0 0 24 24">
                    <path stroke-linecap="round" stroke-linejoin="round" stroke-width="2" d="M21 21l-4.35-4.35M17 11a6 6 0 11-12 0 6 6 0 0112 0z"></path>
                  </svg>
                `}
          </div>
        </div>

        ${lookup.isOpen && lookup.suggestions.length > 0
          ? html`
              <ul
                id="${prefix}-lookup-list"
                role="listbox"
                @mousedown=${(e: MouseEvent) => e.preventDefault()}
                class="absolute z-30 mt-1 w-full rounded-lg border border-gray-200 bg-surface shadow-lg max-h-64 overflow-y-auto divide-y divide-gray-100"
              >
                ${lookup.suggestions.map(
                  (item, idx) => html`
                    <li
                      id="${prefix}-lookup-opt-${idx}"
                      role="option"
                      aria-selected=${idx === lookup.activeIndex ? "true" : "false"}
                      @mousedown=${(e: MouseEvent) => {
                        e.preventDefault();
                        void this.engine.selectAddressSuggestion(prefix, item.id);
                      }}
                      class="px-3.5 py-3 text-sm cursor-pointer transition-colors ${idx === lookup.activeIndex
                        ? "bg-accent/10 text-gray-900"
                        : "hover:bg-gray-50 text-gray-800"}"
                    >
                      <div class="font-medium">${item.label}</div>
                      ${item.description
                        ? html`<div class="text-xs text-gray-500 mt-0.5">${item.description}</div>`
                        : nothing}
                    </li>
                  `,
                )}
              </ul>
            `
          : nothing}
        ${lookup.error
          ? html`<p id="${prefix}-lookup-hint" class="checkout-field-hint !text-amber-700">${lookup.error}</p>`
          : nothing}
      </div>
    `;
  }
}

declare global {
  interface HTMLElementTagNameMap {
    "merchello-address-form": MerchelloAddressFormElement;
  }
}
