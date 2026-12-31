import { html, nothing, type TemplateResult } from "lit";
import { customElement, property } from "lit/decorators.js";
import type { CheckoutEngine } from "../engine/checkout-engine.js";
import { findMatchingSavedAddressId } from "../utils/saved-addresses.js";
import { renderSelectField } from "./form-fields.js";
import { LightDomElement } from "./light-dom-element.js";
import "./merchello-address-form.js";

/**
 * Billing address, asked BEFORE payment. The payment form (and, for card forms that load in the page, the
 * invoice behind it) is built from the billing address, so the checkout collects it first and the pay button
 * can sit directly under the payment details.
 *
 * - Orders with delivery: "use shipping address" is ticked by default, the form only opens when it is unticked.
 * - Digital-only orders: there is no delivery address, so the billing form is always shown.
 */
@customElement("merchello-billing-section")
export class MerchelloBillingSectionElement extends LightDomElement {
  @property({ attribute: false })
  public engine!: CheckoutEngine;

  protected override render(): TemplateResult | typeof nothing {
    if (!this.engine) return nothing;
    const s = this.engine.state;

    return html`
      <section class="checkout-section" aria-labelledby="checkout-billing-heading">
        <div class="checkout-section-header">
          <h2 id="checkout-billing-heading" class="checkout-section-title">
            ${this.engine.t("checkout.billingAddress", "Billing address")}
          </h2>
        </div>

        ${s.requiresShipping && !this.engine.isLocalPickup
          ? html`
              <label class="checkout-check">
                <input
                  type="checkbox"
                  autocomplete="off"
                  .checked=${s.billingSameAsShipping}
                  aria-expanded=${!s.billingSameAsShipping ? "true" : "false"}
                  aria-controls="checkout-billing-address-panel"
                  @change=${(e: Event) => this.engine.setBillingSameAsShipping((e.target as HTMLInputElement).checked)}
                />
                <span>${this.engine.t("checkout.useShippingAsBilling", "Use shipping address as billing address")}</span>
              </label>

              ${!s.billingSameAsShipping
                ? html`
                    <div id="checkout-billing-address-panel" class="checkout-panel mt-3.5 checkout-animate-slide-down">
                      ${this._renderSavedAddressPicker()} ${this._renderAddressForm()}
                    </div>
                  `
                : nothing}
            `
          : html`${this._renderSavedAddressPicker()} ${this._renderAddressForm()}`}
      </section>
    `;
  }

  private _renderAddressForm(): TemplateResult {
    return html`
      <merchello-address-form
        .engine=${this.engine}
        addressType="billing"
        ?requirePhone=${this.engine.state.isBillingPhoneRequired}
      ></merchello-address-form>
    `;
  }

  private _renderSavedAddressPicker(): TemplateResult | typeof nothing {
    const s = this.engine.state;
    if (!s.isLoggedIn || this.engine.isGuestOnlyMode || s.savedAddresses.length === 0) {
      return nothing;
    }

    const savedBillingAddressId = findMatchingSavedAddressId(s.savedAddresses, s.billingAddress);

    return html`
      <div class="mb-3.5">
        ${renderSelectField({
          id: "checkout-saved-billing-address",
          label: this.engine.t("checkout.useSavedBillingAddress", "Use a saved billing address"),
          value: savedBillingAddressId,
          onChange: (e: Event) => {
            const selectEl = e.target as HTMLSelectElement;
            const val = selectEl.value;
            if (val) {
              void this.engine.applySavedAddress("billing", val);
            } else {
              selectEl.value = savedBillingAddressId;
            }
          },
          options: html`
            <option value="">${this.engine.t("checkout.selectSavedAddress", "Select a saved address...")}</option>
            ${s.savedAddresses.map(
              (addr) => html`
                <option value=${addr.id} ?selected=${addr.id === savedBillingAddressId}>
                  ${addr.label || addr.name || addr.addressOne || this.engine.t("checkout.savedAddress", "Saved address")} — ${[addr.addressOne, addr.townCity, addr.postalCode].filter(Boolean).join(", ")}
                </option>
              `,
            )}
          `,
        })}
      </div>
    `;
  }
}

declare global {
  interface HTMLElementTagNameMap {
    "merchello-billing-section": MerchelloBillingSectionElement;
  }
}
