import { html, nothing, type TemplateResult } from "lit";
import { customElement, property } from "lit/decorators.js";
import type { CheckoutEngine } from "../engine/checkout-engine.js";
import type { AddressDto } from "../types/checkout.types.js";
import { getPostalCodeLabel, getRegionLabel } from "../utils/formatting.js";
import { isPostalCodeRequired } from "../utils/validation.js";
import { LightDomElement } from "./light-dom-element.js";

@customElement("merchello-address-form")
export class MerchelloAddressFormElement extends LightDomElement {
  @property({ attribute: false })
  public engine!: CheckoutEngine;

  @property({ type: String })
  public addressType: "shipping" | "billing" = "shipping";

  @property({ type: Boolean })
  public requirePhone = false;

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

  private _onFieldBlur(): void {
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
    const lookup = prefix === "shipping" ? s.shippingLookup : s.billingLookup;
    const showLookup = this._isLookupSupported(addr.countryCode);

    const autocompleteSection = prefix === "shipping" ? "shipping" : "billing";
    const err = (field: string): string | undefined => s.errors[`${prefix}.${field}`];
    const postalRequired = isPostalCodeRequired(addr.countryCode);
    const translate = (k: string, fb: string, ...a: Array<string | number>): string => this.engine.t(k, fb, ...a);
    const regionLabel = getRegionLabel(addr.countryCode, translate);
    const postalLabel = getPostalCodeLabel(addr.countryCode, translate);
    const activeDescendantId =
      lookup.isOpen && lookup.activeIndex >= 0 ? `${prefix}-lookup-opt-${lookup.activeIndex}` : nothing;

    return html`
      <div class="space-y-3">
        <!-- Country / Region FIRST (Shopify Delivery-first pattern) -->
        <div>
          <label for="${prefix}-country" class="checkout-label-compact">
            ${this.engine.t("checkout.countryRegion", "Country / Region")} <span class="text-red-500" aria-hidden="true">*</span>
          </label>
          <select
            id="${prefix}-country"
            name="${prefix}Country"
            autocomplete="${autocompleteSection} country"
            .value=${addr.countryCode}
            @change=${(e: Event) => this._onFieldInput("countryCode", e)}
            @blur=${() => this._onFieldBlur()}
            aria-invalid=${err("countryCode") ? "true" : "false"}
            aria-describedby=${err("countryCode") ? `${prefix}-countryCode-error` : nothing}
            class="checkout-input-compact ${err("countryCode") ? "checkout-input-error" : ""}"
          >
            <option value="">${this.engine.t("checkout.selectCountry", "Select country")}</option>
            ${countries.map(
              (c) => html`
                <option value=${c.code} ?selected=${c.code.toUpperCase() === addr.countryCode.toUpperCase()}>
                  ${c.name}
                </option>
              `,
            )}
          </select>
          ${err("countryCode") ? html`<p id="${prefix}-countryCode-error" role="alert" class="checkout-error text-xs">${err("countryCode")}</p>` : nothing}
        </div>

        <!-- Full Name -->
        <div>
          <label for="${prefix}-name" class="checkout-label-compact">
            ${this.engine.t("checkout.fullName", "Full name")} <span class="text-red-500" aria-hidden="true">*</span>
          </label>
          <input
            id="${prefix}-name"
            name="${prefix}Name"
            type="text"
            autocomplete="${autocompleteSection} name"
            .value=${addr.name}
            @input=${(e: Event) => this._onFieldInput("name", e)}
            @blur=${() => this._onFieldBlur()}
            placeholder=${this.engine.t("checkout.fullName", "Full name")}
            aria-invalid=${err("name") ? "true" : "false"}
            aria-describedby=${err("name") ? `${prefix}-name-error` : nothing}
            class="checkout-input-compact ${err("name") ? "checkout-input-error" : ""}"
          />
          ${err("name") ? html`<p id="${prefix}-name-error" role="alert" class="checkout-error text-xs">${err("name")}</p>` : nothing}
        </div>

        <!-- Company (Optional) -->
        <div>
          <label for="${prefix}-company" class="checkout-label-compact">
            ${this.engine.t("checkout.company", "Company")} <span class="text-gray-400 font-normal">(${this.engine.t("checkout.optional", "optional")})</span>
          </label>
          <input
            id="${prefix}-company"
            name="${prefix}Company"
            type="text"
            autocomplete="${autocompleteSection} organization"
            .value=${addr.company}
            @input=${(e: Event) => this._onFieldInput("company", e)}
            @blur=${() => this._onFieldBlur()}
            placeholder=${this.engine.t("checkout.companyName", "Company name")}
            class="checkout-input-compact"
          />
        </div>

        <!-- Address Lookup Autocomplete (when enabled for selected country) -->
        ${showLookup
          ? html`
              <div class="relative">
                <label for="${prefix}-lookup" class="checkout-label-compact">
                  ${this.engine.t("checkout.addressSearch", "Address search")} <span class="text-gray-400 font-normal">(${this.engine.t("checkout.quickFill", "quick fill")})</span>
                </label>
                <div class="relative">
                  <input
                    id="${prefix}-lookup"
                    type="text"
                    role="combobox"
                    aria-autocomplete="list"
                    aria-expanded=${lookup.isOpen ? "true" : "false"}
                    aria-controls="${prefix}-lookup-list"
                    aria-activedescendant=${activeDescendantId}
                    .value=${lookup.query}
                    @input=${(e: Event) => this.engine.onAddressLookupInput(prefix, (e.target as HTMLInputElement).value)}
                    @keydown=${(e: KeyboardEvent) => this._onLookupKeydown(e)}
                    @blur=${() => window.setTimeout(() => this.engine.setAddressLookupOpen(prefix, false), 150)}
                    placeholder=${this.engine.t("checkout.addressLookupPlaceholder", "Start typing your address or postcode...")}
                    class="checkout-input-compact pr-9"
                  />
                  ${lookup.isLoading
                    ? html`
                        <span class="absolute right-3 top-1/2 -translate-y-1/2 text-gray-400" aria-hidden="true">
                          <svg class="animate-spin h-4 w-4" viewBox="0 0 24 24">
                            <circle class="opacity-25" cx="12" cy="12" r="10" stroke="currentColor" stroke-width="4" fill="none"></circle>
                            <path class="opacity-75" fill="currentColor" d="M4 12a8 8 0 018-8V0C5.373 0 0 5.373 0 12h4z"></path>
                          </svg>
                        </span>
                      `
                    : nothing}
                </div>

                ${lookup.isOpen && lookup.suggestions.length > 0
                  ? html`
                      <ul
                        id="${prefix}-lookup-list"
                        role="listbox"
                        class="absolute z-30 mt-1 w-full rounded-lg border border-gray-200 bg-white shadow-lg max-h-60 overflow-y-auto divide-y divide-gray-100"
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
                              class="px-3.5 py-2.5 text-sm cursor-pointer transition-colors ${idx === lookup.activeIndex
                                ? "bg-accent/10 text-gray-900"
                                : "hover:bg-gray-50 text-gray-800"}"
                            >
                              <div class="font-medium">${item.label}</div>
                              ${item.description
                                ? html`<div class="text-xs text-gray-500">${item.description}</div>`
                                : nothing}
                            </li>
                          `,
                        )}
                      </ul>
                    `
                  : nothing}
                ${lookup.error ? html`<p class="text-xs text-amber-700 mt-1">${lookup.error}</p>` : nothing}
              </div>
            `
          : nothing}

        <!-- Street Address Line 1 -->
        <div>
          <label for="${prefix}-address-one" class="checkout-label-compact">
            ${this.engine.t("checkout.address", "Address")} <span class="text-red-500" aria-hidden="true">*</span>
          </label>
          <input
            id="${prefix}-address-one"
            name="${prefix}AddressOne"
            type="text"
            autocomplete="${autocompleteSection} address-line1"
            .value=${addr.addressOne}
            @input=${(e: Event) => this._onFieldInput("addressOne", e)}
            @blur=${() => this._onFieldBlur()}
            placeholder=${this.engine.t("checkout.streetAddress", "Street address")}
            aria-invalid=${err("addressOne") ? "true" : "false"}
            aria-describedby=${err("addressOne") ? `${prefix}-addressOne-error` : nothing}
            class="checkout-input-compact ${err("addressOne") ? "checkout-input-error" : ""}"
          />
          ${err("addressOne") ? html`<p id="${prefix}-addressOne-error" role="alert" class="checkout-error text-xs">${err("addressOne")}</p>` : nothing}
        </div>

        <!-- Address Line 2 (with explicit label for accessibility) -->
        <div>
          <label for="${prefix}-address-two" class="checkout-label-compact">
            ${this.engine.t("checkout.addressLine2", "Apartment, suite, etc.")} <span class="text-gray-400 font-normal">(${this.engine.t("checkout.optional", "optional")})</span>
          </label>
          <input
            id="${prefix}-address-two"
            name="${prefix}AddressTwo"
            type="text"
            autocomplete="${autocompleteSection} address-line2"
            .value=${addr.addressTwo}
            @input=${(e: Event) => this._onFieldInput("addressTwo", e)}
            @blur=${() => this._onFieldBlur()}
            placeholder=${this.engine.t("checkout.addressLine2Placeholder", "Apartment, suite, unit, floor")}
            class="checkout-input-compact"
          />
        </div>

        <!-- City / State-Region / Postal Code responsive row -->
        <div class="grid grid-cols-1 sm:grid-cols-3 gap-3">
          <div>
            <label for="${prefix}-city" class="checkout-label-compact">
              ${this.engine.t("checkout.city", "City")} <span class="text-red-500" aria-hidden="true">*</span>
            </label>
            <input
              id="${prefix}-city"
              name="${prefix}City"
              type="text"
              autocomplete="${autocompleteSection} address-level2"
              .value=${addr.townCity}
              @input=${(e: Event) => this._onFieldInput("townCity", e)}
              @blur=${() => this._onFieldBlur()}
              placeholder=${this.engine.t("checkout.city", "City")}
              aria-invalid=${err("townCity") ? "true" : "false"}
              aria-describedby=${err("townCity") ? `${prefix}-townCity-error` : nothing}
              class="checkout-input-compact ${err("townCity") ? "checkout-input-error" : ""}"
            />
            ${err("townCity") ? html`<p id="${prefix}-townCity-error" role="alert" class="checkout-error text-xs">${err("townCity")}</p>` : nothing}
          </div>

          <div>
            <label for="${prefix}-region" class="checkout-label-compact">
              ${regionLabel}
              ${regions.length > 0
                ? html`<span class="text-red-500" aria-hidden="true">*</span>`
                : html`<span class="text-gray-400 font-normal">(${this.engine.t("checkout.optional", "optional")})</span>`}
            </label>
            ${regions.length > 0
              ? html`
                  <select
                    id="${prefix}-region"
                    name="${prefix}Region"
                    autocomplete="${autocompleteSection} address-level1"
                    .value=${addr.regionCode}
                    ?disabled=${isLoadingRegions}
                    @change=${(e: Event) => this._onFieldInput("regionCode", e)}
                    @blur=${() => this._onFieldBlur()}
                    aria-invalid=${err("regionCode") ? "true" : "false"}
                    aria-describedby=${err("regionCode") ? `${prefix}-regionCode-error` : nothing}
                    class="checkout-input-compact ${err("regionCode") ? "checkout-input-error" : ""}"
                  >
                    <option value="">${this.engine.t("checkout.selectRegion", "Select {0}", regionLabel.toLowerCase())}</option>
                    ${regions.map(
                      (r) => html`
                        <option value=${r.regionCode} ?selected=${r.regionCode.toUpperCase() === addr.regionCode.toUpperCase()}>
                          ${r.name}
                        </option>
                      `,
                    )}
                  </select>
                `
              : html`
                  <input
                    id="${prefix}-region"
                    name="${prefix}Region"
                    type="text"
                    autocomplete="${autocompleteSection} address-level1"
                    .value=${addr.countyState}
                    @input=${(e: Event) => this._onFieldInput("countyState", e)}
                    @blur=${() => this._onFieldBlur()}
                    placeholder="${regionLabel}"
                    aria-invalid=${err("regionCode") ? "true" : "false"}
                    aria-describedby=${err("regionCode") ? `${prefix}-regionCode-error` : nothing}
                    class="checkout-input-compact ${err("regionCode") ? "checkout-input-error" : ""}"
                  />
                `}
            ${err("regionCode") ? html`<p id="${prefix}-regionCode-error" role="alert" class="checkout-error text-xs">${err("regionCode")}</p>` : nothing}
          </div>

          <div>
            <label for="${prefix}-postal" class="checkout-label-compact">
              ${postalLabel}
              ${postalRequired
                ? html`<span class="text-red-500" aria-hidden="true">*</span>`
                : html`<span class="text-gray-400 font-normal">(${this.engine.t("checkout.optional", "optional")})</span>`}
            </label>
            <input
              id="${prefix}-postal"
              name="${prefix}PostalCode"
              type="text"
              autocomplete="${autocompleteSection} postal-code"
              .value=${addr.postalCode}
              @input=${(e: Event) => this._onFieldInput("postalCode", e)}
              @blur=${() => this._onFieldBlur()}
              placeholder="${postalLabel}"
              aria-invalid=${err("postalCode") ? "true" : "false"}
              aria-describedby=${err("postalCode") ? `${prefix}-postalCode-error` : nothing}
              class="checkout-input-compact ${err("postalCode") ? "checkout-input-error" : ""}"
            />
            ${err("postalCode") ? html`<p id="${prefix}-postalCode-error" role="alert" class="checkout-error text-xs">${err("postalCode")}</p>` : nothing}
          </div>
        </div>

        <!-- Phone -->
        <div>
          <label for="${prefix}-phone" class="checkout-label-compact">
            ${this.engine.t("checkout.phone", "Phone")}
            ${this.requirePhone
              ? html`<span class="text-red-500" aria-hidden="true">*</span>`
              : html`<span class="text-gray-400 font-normal">(${this.engine.t("checkout.phoneOptionalDelivery", "optional, for delivery updates")})</span>`}
          </label>
          <input
            id="${prefix}-phone"
            name="${prefix}Phone"
            type="tel"
            autocomplete="${autocompleteSection} tel"
            inputmode="tel"
            .value=${addr.phone}
            @input=${(e: Event) => this._onFieldInput("phone", e)}
            @blur=${() => this._onFieldBlur()}
            placeholder=${this.engine.t("checkout.phoneNumber", "Phone number")}
            aria-invalid=${err("phone") ? "true" : "false"}
            aria-describedby=${err("phone") ? `${prefix}-phone-error` : nothing}
            class="checkout-input-compact ${err("phone") ? "checkout-input-error" : ""}"
          />
          ${err("phone") ? html`<p id="${prefix}-phone-error" role="alert" class="checkout-error text-xs">${err("phone")}</p>` : nothing}
        </div>
      </div>
    `;
  }
}

declare global {
  interface HTMLElementTagNameMap {
    "merchello-address-form": MerchelloAddressFormElement;
  }
}
