import { html, nothing, type TemplateResult } from "lit";
import { customElement, property } from "lit/decorators.js";
import type { CheckoutEngine } from "../engine/checkout-engine.js";
import type { CheckoutShippingOptionDto, ShippingGroupDto } from "../types/checkout.types.js";
import { buildDeliveryDateConstraints } from "../utils/formatting.js";
import { LightDomElement } from "./light-dom-element.js";

@customElement("merchello-shipping-section")
export class MerchelloShippingSectionElement extends LightDomElement {
  @property({ attribute: false })
  public engine!: CheckoutEngine;

  protected override render(): TemplateResult | typeof nothing {
    if (!this.engine) return nothing;
    const s = this.engine.state;

    const stockErrors = s.basket.errors.filter((e) => e.isStockError);
    const shippingErrors = s.basket.errors.filter((e) => e.isShippingError && !e.isStockError);

    // Non-shipping orders (digital-only, gift-card-only, non-shippable custom items) skip shipping selection,
    // but must still surface stock/availability errors.
    if (!s.requiresShipping) {
      return html`
        <section class="checkout-section" aria-labelledby="checkout-shipping-heading">
          <h2 id="checkout-shipping-heading" class="font-heading text-lg font-semibold text-gray-900 mb-3">
            ${this.engine.t("checkout.delivery", "Delivery")}
          </h2>
          ${stockErrors.length > 0
            ? html`
                <div role="alert" class="rounded-lg border border-amber-300 bg-amber-50 p-4 mb-3">
                  <div class="flex items-start gap-2.5">
                    <svg class="w-5 h-5 text-amber-600 mt-0.5 flex-shrink-0" fill="currentColor" viewBox="0 0 20 20" aria-hidden="true">
                      <path fill-rule="evenodd" d="M8.485 2.495c.673-1.167 2.357-1.167 3.03 0l6.28 10.875c.673 1.167-.168 2.625-1.516 2.625H3.72c-1.347 0-2.189-1.458-1.515-2.625L8.485 2.495zM10 6a.75.75 0 01.75.75v3.5a.75.75 0 01-1.5 0v-3.5A.75.75 0 0110 6zm0 9a1 1 0 100-2 1 1 0 000 2z" clip-rule="evenodd"/>
                    </svg>
                    <div>
                      <p class="text-sm font-semibold text-amber-900">${this.engine.t("checkout.outOfStockHeading", "Some items are out of stock or unavailable")}</p>
                      <ul class="mt-1.5 space-y-1">
                        ${stockErrors.map((err) => html`<li class="text-xs text-amber-800">${err.message}</li>`)}
                      </ul>
                    </div>
                  </div>
                </div>
              `
            : nothing}
          <div class="flex items-start gap-3 rounded-lg border border-green-200 bg-green-50 p-4">
            <svg class="w-5 h-5 text-green-600 mt-0.5 flex-shrink-0" fill="none" stroke="currentColor" viewBox="0 0 24 24" aria-hidden="true">
              <path stroke-linecap="round" stroke-linejoin="round" stroke-width="2" d="M4 16v1a3 3 0 003 3h10a3 3 0 003-3v-1m-4-4l-4 4m0 0l-4-4m4 4V4"></path>
            </svg>
            <div>
              <p class="text-sm font-medium text-green-900">
                ${s.hasDigitalProducts
                  ? this.engine.t("checkout.instantDigitalDelivery", "Instant digital delivery")
                  : this.engine.t("checkout.noShippingRequired", "No shipping required")}
              </p>
              <p class="text-xs text-green-700 mt-0.5">
                ${s.hasDigitalProducts
                  ? this.engine.t(
                      "checkout.instantDigitalDeliveryBody",
                      "No shipping required. Your download links will be ready immediately on your order confirmation page and sent by email.",
                    )
                  : this.engine.t(
                      "checkout.noShippingRequiredBody",
                      "Your order does not require physical shipping and will be delivered electronically upon confirmation.",
                    )}
              </p>
            </div>
          </div>
        </section>
      `;
    }

    const hasMissingGroupOptions = s.shippingGroups.some((g) => g.shippingOptions.length === 0);

    return html`
      <section class="checkout-section" aria-labelledby="checkout-shipping-heading">
        <div class="flex items-center justify-between gap-2 mb-3">
          <h2 id="checkout-shipping-heading" class="font-heading text-lg font-semibold text-gray-900">
            ${this.engine.t("checkout.shippingMethod", "Shipping method")}
          </h2>
          ${s.shippingGroups.length > 1
            ? html`
                <span class="text-xs font-medium text-gray-500">
                  ${s.shippingGroups.length} ${this.engine.t("checkout.shipments", "shipments")}
                </span>
              `
            : nothing}
        </div>

        <div class="relative">
          <!-- Loading overlay when updating existing options -->
          ${s.isShippingLoading && s.shippingGroups.length > 0
            ? html`
                <div
                  class="absolute inset-0 bg-white/70 backdrop-blur-[1px] z-10 flex items-center justify-center rounded-lg"
                  role="status"
                  aria-label=${this.engine.t("checkout.updatingShippingOptions", "Updating shipping options")}
                >
                  <div class="flex items-center gap-2 text-sm text-gray-600 bg-white px-3 py-1.5 rounded-full shadow-sm border border-gray-200">
                    <svg class="animate-spin h-4 w-4 text-accent" viewBox="0 0 24 24">
                      <circle class="opacity-25" cx="12" cy="12" r="10" stroke="currentColor" stroke-width="4" fill="none"></circle>
                      <path class="opacity-75" fill="currentColor" d="M4 12a8 8 0 018-8V0C5.373 0 0 5.373 0 12h4z"></path>
                    </svg>
                    <span>${this.engine.t("checkout.updatingShippingRates", "Updating shipping rates...")}</span>
                  </div>
                </div>
              `
            : nothing}

          <!-- Initial loading skeleton -->
          ${s.isShippingLoading && s.shippingGroups.length === 0
            ? html`
                <div class="space-y-2.5">
                  <div class="h-16 checkout-skeleton rounded-lg"></div>
                  <div class="h-16 checkout-skeleton rounded-lg"></div>
                </div>
              `
            : nothing}

          ${s.isShippingLoading && s.showSlowShippingMessage
            ? html`<p class="text-xs text-gray-500 text-center py-2">${this.engine.t("checkout.slowShippingMessage", "Calculating live carrier rates, taking a little longer than usual...")}</p>`
            : nothing}

          <div class="${s.isShippingLoading && s.shippingGroups.length > 0 ? "opacity-50 pointer-events-none select-none" : ""} transition-opacity">
            <!-- Prompt when country not chosen -->
            ${!s.isShippingLoading && !s.shippingAddress.countryCode && s.shippingGroups.length === 0
              ? html`
                  <div class="rounded-lg border border-gray-200 bg-gray-50 p-4 text-sm text-gray-600">
                    ${this.engine.t("checkout.enterDeliveryAddressPrompt", "Enter your delivery address above to view available shipping methods.")}
                  </div>
                `
              : nothing}

            <!-- Shipping API error -->
            ${!s.isShippingLoading && s.shippingError
              ? html`
                  <div role="alert" class="rounded-lg border border-red-200 bg-red-50 p-4 mb-3">
                    <p class="text-sm text-red-700">${s.shippingError}</p>
                    <button
                      type="button"
                      @click=${() => void this.engine.recalculateShipping()}
                      class="mt-2 text-xs font-medium text-red-700 underline hover:text-red-900"
                    >
                      ${this.engine.t("checkout.tryAgain", "Try again")}
                    </button>
                  </div>
                `
              : nothing}

            <!-- Stock / availability alerts -->
            ${!s.isShippingLoading && stockErrors.length > 0
              ? html`
                  <div role="alert" class="rounded-lg border border-amber-300 bg-amber-50 p-4 mb-3">
                    <div class="flex items-start gap-2.5">
                      <svg class="w-5 h-5 text-amber-600 mt-0.5 flex-shrink-0" fill="currentColor" viewBox="0 0 20 20" aria-hidden="true">
                        <path fill-rule="evenodd" d="M8.485 2.495c.673-1.167 2.357-1.167 3.03 0l6.28 10.875c.673 1.167-.168 2.625-1.516 2.625H3.72c-1.347 0-2.189-1.458-1.515-2.625L8.485 2.495zM10 6a.75.75 0 01.75.75v3.5a.75.75 0 01-1.5 0v-3.5A.75.75 0 0110 6zm0 9a1 1 0 100-2 1 1 0 000 2z" clip-rule="evenodd"/>
                      </svg>
                      <div>
                        <p class="text-sm font-semibold text-amber-900">${this.engine.t("checkout.outOfStockHeading", "Some items are out of stock or unavailable")}</p>
                        <ul class="mt-1.5 space-y-1">
                          ${stockErrors.map((err) => html`<li class="text-xs text-amber-800">${err.message}</li>`)}
                        </ul>
                      </div>
                    </div>
                  </div>
                `
              : nothing}

            <!-- Item unshippable alerts -->
            ${!s.isShippingLoading && shippingErrors.length > 0
              ? html`
                  <div role="alert" class="rounded-lg border border-amber-300 bg-amber-50 p-4 mb-3">
                    <div class="flex items-start gap-2.5">
                      <svg class="w-5 h-5 text-amber-600 mt-0.5 flex-shrink-0" fill="currentColor" viewBox="0 0 20 20" aria-hidden="true">
                        <path fill-rule="evenodd" d="M8.485 2.495c.673-1.167 2.357-1.167 3.03 0l6.28 10.875c.673 1.167-.168 2.625-1.516 2.625H3.72c-1.347 0-2.189-1.458-1.515-2.625L8.485 2.495zM10 6a.75.75 0 01.75.75v3.5a.75.75 0 01-1.5 0v-3.5A.75.75 0 0110 6zm0 9a1 1 0 100-2 1 1 0 000 2z" clip-rule="evenodd"/>
                      </svg>
                      <div>
                        <p class="text-sm font-semibold text-amber-900">${this.engine.t("checkout.cannotShipHeading", "Some items cannot ship to this address")}</p>
                        <ul class="mt-1.5 space-y-1">
                          ${shippingErrors.map((err) => html`<li class="text-xs text-amber-800">${err.message}</li>`)}
                        </ul>
                      </div>
                    </div>
                  </div>
                `
              : nothing}

            <!-- Multi-warehouse info banner -->
            ${!s.isShippingLoading && s.shippingGroups.length > 1
              ? html`
                  <div class="rounded-lg border border-blue-200 bg-blue-50 px-3.5 py-2.5 mb-3 text-xs text-blue-900">
                    ${this.engine.t(
                      "checkout.multiWarehouseBanner",
                      "Your order will ship in {0} separate shipments with individual tracking.",
                      s.shippingGroups.length,
                    )}
                  </div>
                `
              : nothing}

            ${!s.isShippingLoading && !s.shippingError && hasMissingGroupOptions
              ? html`
                  <div role="alert" class="rounded-lg border border-red-200 bg-red-50 p-3.5 mb-3 text-sm text-red-800">
                    ${this.engine.t("checkout.noShippingForPartOfOrder", "No shipping methods are available for part of your order to this destination.")}
                  </div>
                `
              : nothing}

            <!-- Shipment Groups (keep visible even when a selection error banner is displayed) -->
            ${s.shippingGroups.length > 0
              ? html`
                  <div class="space-y-4">
                    ${s.shippingGroups.map((group, index) =>
                      this._renderShippingGroup(group, index, s.shippingGroups.length),
                    )}
                  </div>
                `
              : nothing}
          </div>
        </div>
      </section>
    `;
  }

  private _renderShippingGroup(
    group: ShippingGroupDto,
    index: number,
    totalGroups: number,
  ): TemplateResult {
    const s = this.engine.state;
    const selectedKey = s.shippingSelections[group.groupId] ?? "";
    const selectedOption = group.shippingOptions.find((o) => o.selectionKey === selectedKey);
    const showGroupHeader = totalGroups > 1;

    return html`
      <div class="rounded-xl border border-gray-200 bg-white overflow-hidden">
        ${showGroupHeader
          ? html`
              <div class="bg-gray-50 px-4 py-2.5 border-b border-gray-200">
                <div class="flex items-center justify-between gap-2">
                  <p class="text-sm font-semibold text-gray-900">
                    ${this.engine.t("checkout.shipmentOf", "Shipment {0} of {1}", index + 1, totalGroups)}
                    ${group.groupName ? html`<span class="font-normal text-gray-500"> — ${group.groupName}</span>` : nothing}
                  </p>
                </div>
                <div class="mt-1.5 flex flex-wrap gap-1.5">
                  ${group.lineItems.map(
                    (item) => html`
                      <span class="inline-flex items-center rounded-md bg-white border border-gray-200 px-2 py-0.5 text-xs text-gray-700">
                        ${item.productRootName || item.name}${item.quantity > 1 ? ` × ${item.quantity}` : ""}
                      </span>
                    `,
                  )}
                </div>
              </div>
            `
          : nothing}

        <div class="p-2.5 space-y-2" role="radiogroup" aria-label=${showGroupHeader ? group.groupName : this.engine.t("checkout.shippingMethods", "Shipping methods")}>
          ${group.rateError
            ? html`<p class="px-2 text-xs text-amber-700">${group.rateError}</p>`
            : nothing}

          ${group.shippingOptions.length === 0
            ? html`
                <div role="alert" class="rounded-lg border border-red-200 bg-red-50 p-3 text-sm text-red-700">
                  ${this.engine.t("checkout.noShippingForShipment", "No shipping methods are available for this shipment.")}
                </div>
              `
            : group.shippingOptions.map((option) => this._renderOptionCard(group.groupId, option, selectedKey))}

          ${selectedOption?.allowsDeliveryDateSelection
            ? this._renderDeliveryDatePicker(group.groupId, selectedOption)
            : nothing}
        </div>
      </div>
    `;
  }

  private _renderOptionCard(
    groupId: string,
    option: CheckoutShippingOptionDto,
    selectedKey: string,
  ): TemplateResult {
    const isSelected = selectedKey === option.selectionKey;
    return html`
      <label
        class="flex items-start gap-3 p-3 rounded-lg border cursor-pointer transition-all ${isSelected
          ? "border-accent bg-accent/5 ring-1 ring-accent"
          : "border-gray-200 hover:border-gray-300 bg-white"}"
      >
        <input
          type="radio"
          name="shipping-${groupId}"
          .value=${option.selectionKey}
          .checked=${isSelected}
          @change=${() => void this.engine.selectShippingOption(groupId, option)}
          class="mt-0.5 w-4 h-4 text-accent focus:ring-accent"
        />
        <div class="flex-1 min-w-0">
          <div class="flex flex-wrap items-center gap-1.5">
            <span class="text-sm font-medium text-gray-900">${option.name}</span>
            ${option.isNextDay
              ? html`<span class="inline-flex items-center rounded px-1.5 py-0.5 text-[11px] font-semibold bg-green-100 text-green-800">${this.engine.t("checkout.nextDay", "Next Day")}</span>`
              : nothing}
          </div>
          ${option.deliveryDescription
            ? html`<p class="text-xs text-gray-500 mt-0.5">${option.deliveryDescription}</p>`
            : nothing}
          ${option.isFallbackRate
            ? html`<p class="text-xs text-amber-700 mt-0.5">${this.engine.t("checkout.estimatedCarrierRate", "Estimated carrier rate (confirmed at payment)")}</p>`
            : nothing}
        </div>
        <div class="flex-shrink-0 text-right">
          ${option.cost === 0
            ? html`<span class="inline-flex items-center rounded-full bg-green-100 px-2.5 py-0.5 text-xs font-semibold text-green-800">${this.engine.t("checkout.free", "FREE")}</span>`
            : html`<span class="text-sm font-semibold text-gray-900">${option.formattedCost}</span>`}
        </div>
      </label>
    `;
  }

  private _renderDeliveryDatePicker(
    groupId: string,
    option: CheckoutShippingOptionDto,
  ): TemplateResult {
    const s = this.engine.state;
    const constraints = buildDeliveryDateConstraints(option);
    const chosenDate = s.deliveryDates[groupId] ?? "";
    const dateError = s.errors[`deliveryDate.${groupId}`];

    return html`
      <div class="mt-2 rounded-lg border border-gray-200 bg-gray-50 p-3">
        <div class="flex items-center justify-between gap-2 mb-1.5">
          <label for="delivery-date-${groupId}" class="text-xs font-medium text-gray-700">
            ${option.isDeliveryDateGuaranteed
              ? this.engine.t("checkout.guaranteedDeliveryDate", "Guaranteed delivery date")
              : this.engine.t("checkout.preferredDeliveryDate", "Preferred delivery date")}
            <span class="text-gray-400 font-normal">(${this.engine.t("checkout.optional", "optional")})</span>
          </label>
          <span
            class="inline-flex items-center rounded-full px-2 py-0.5 text-[11px] font-medium ${option.isDeliveryDateGuaranteed
              ? "bg-green-100 text-green-800"
              : "bg-gray-200 text-gray-700"}"
          >
            ${option.isDeliveryDateGuaranteed
              ? this.engine.t("checkout.guaranteed", "Guaranteed")
              : this.engine.t("checkout.estimated", "Estimated")}
          </span>
        </div>
        <input
          id="delivery-date-${groupId}"
          type="date"
          min=${constraints.minDate}
          max=${constraints.maxDate ?? nothing}
          .value=${chosenDate}
          aria-invalid=${dateError ? "true" : "false"}
          aria-describedby=${dateError ? `delivery-date-error-${groupId}` : nothing}
          @change=${(e: Event) => void this.engine.selectDeliveryDate(groupId, (e.target as HTMLInputElement).value)}
          class="checkout-input-compact bg-white ${dateError ? "checkout-input-error" : ""}"
        />
        ${dateError ? html`<p id="delivery-date-error-${groupId}" role="alert" class="checkout-error text-xs">${dateError}</p>` : nothing}
      </div>
    `;
  }
}

declare global {
  interface HTMLElementTagNameMap {
    "merchello-shipping-section": MerchelloShippingSectionElement;
  }
}
