import { html, nothing, type TemplateResult } from "lit";
import { customElement, property } from "lit/decorators.js";
import type { CheckoutEngine } from "../engine/checkout-engine.js";
import type { BasketErrorDto, CheckoutShippingOptionDto, ShippingGroupDto } from "../types/checkout.types.js";
import { buildDeliveryDateConstraints } from "../utils/formatting.js";
import { noticeIcons, renderTextField, spinnerIcon } from "./form-fields.js";
import { LightDomElement } from "./light-dom-element.js";

@customElement("merchello-shipping-section")
export class MerchelloShippingSectionElement extends LightDomElement {
  @property({ attribute: false })
  public engine!: CheckoutEngine;

  protected override render(): TemplateResult | typeof nothing {
    if (!this.engine) return nothing;
    const s = this.engine.state;

    // Local pickup selection and location details render inline inside the Delivery section.
    if (this.engine.isLocalPickup) {
      return nothing;
    }

    const stockErrors = s.basket.errors.filter((e) => e.isStockError);
    const shippingErrors = s.basket.errors.filter((e) => e.isShippingError && !e.isStockError);
    const scopedError = this.engine.generalErrorScope === "shipping" ? s.generalError : "";

    // Non-shipping orders (digital-only, gift-card-only, non-shippable custom items) skip shipping selection,
    // but must still surface stock/availability errors.
    if (!s.requiresShipping) {
      // A quote with only bespoke items can have a delivery charge, which the order summary shows. Buyers of a
      // download are always told how they get it.
      const isDeliveryCharged = s.basket.displayShipping > 0 && !s.hasDigitalProducts;
      if (isDeliveryCharged && !scopedError && stockErrors.length === 0) {
        return nothing;
      }

      return html`
        <section class="checkout-section" aria-labelledby="checkout-shipping-heading">
          <div class="checkout-section-header">
            <h2 id="checkout-shipping-heading" class="checkout-section-title">
              ${this.engine.t("checkout.delivery", "Delivery")}
            </h2>
          </div>
          <div class="space-y-3">
            ${this._renderScopedError(scopedError)}
            ${stockErrors.length > 0
              ? this._renderItemIssues(
                  this.engine.t("checkout.outOfStockHeading", "Some items are out of stock or unavailable"),
                  stockErrors,
                )
              : nothing}
            ${isDeliveryCharged
              ? nothing
              : html`
                  <div class="checkout-notice checkout-notice--success">
                    <svg fill="none" stroke="currentColor" viewBox="0 0 24 24" aria-hidden="true">
                      <path stroke-linecap="round" stroke-linejoin="round" stroke-width="2" d="M4 16v1a3 3 0 003 3h10a3 3 0 003-3v-1m-4-4l-4 4m0 0l-4-4m4 4V4"></path>
                    </svg>
                    <div>
                      <p class="font-semibold">
                        ${s.hasDigitalProducts
                          ? this.engine.t("checkout.instantDigitalDelivery", "Instant digital delivery")
                          : this.engine.t("checkout.noShippingRequired", "No shipping required")}
                      </p>
                      <p class="mt-0.5 text-[0.8125rem] text-green-800">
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
                `}
          </div>
        </section>
      `;
    }

    const hasMissingGroupOptions = s.shippingGroups.some((g) => g.shippingOptions.length === 0);
    const isRefreshing = s.isShippingLoading && s.shippingGroups.length > 0;

    return html`
      <section class="checkout-section" aria-labelledby="checkout-shipping-heading">
        <div class="checkout-section-header">
          <h2 id="checkout-shipping-heading" class="checkout-section-title">
            ${this.engine.t("checkout.shippingMethod", "Shipping method")}
          </h2>
          ${s.shippingGroups.length > 1
            ? html`
                <span class="text-sm text-gray-500">
                  ${s.shippingGroups.length} ${this.engine.t("checkout.shipments", "shipments")}
                </span>
              `
            : nothing}
        </div>

        <div class="relative" aria-busy=${s.isShippingLoading ? "true" : "false"}>
          <!-- Loading pill when refreshing existing options -->
          ${isRefreshing
            ? html`
                <div
                  class="absolute inset-0 z-10 flex items-center justify-center"
                  role="status"
                  aria-label=${this.engine.t("checkout.updatingShippingOptions", "Updating shipping options")}
                >
                  <div class="flex items-center gap-2 rounded-full border border-gray-200 bg-surface px-3.5 py-2 text-sm text-gray-700 shadow-md">
                    <span class="text-accent">${spinnerIcon("h-4 w-4")}</span>
                    <span>${this.engine.t("checkout.updatingShippingRates", "Updating shipping rates...")}</span>
                  </div>
                </div>
              `
            : nothing}

          <!-- Initial loading skeleton -->
          ${s.isShippingLoading && s.shippingGroups.length === 0
            ? html`
                <div class="space-y-px" role="status" aria-label=${this.engine.t("checkout.updatingShippingOptions", "Updating shipping options")}>
                  <div class="h-[3.75rem] checkout-skeleton rounded-t-xl rounded-b-none"></div>
                  <div class="h-[3.75rem] checkout-skeleton rounded-b-xl rounded-t-none"></div>
                </div>
              `
            : nothing}

          ${s.isShippingLoading && s.showSlowShippingMessage
            ? html`<p class="checkout-field-hint text-center py-1">${this.engine.t("checkout.slowShippingMessage", "Calculating live carrier rates, taking a little longer than usual...")}</p>`
            : nothing}

          <div class="space-y-3 transition-opacity ${isRefreshing ? "opacity-40 pointer-events-none select-none" : ""}">
            ${this._renderScopedError(scopedError)}

            <!-- Prompt when country not chosen -->
            ${!s.isShippingLoading && !s.shippingAddress.countryCode && s.shippingGroups.length === 0
              ? html`
                  <div class="checkout-notice checkout-notice--neutral">
                    ${this.engine.t("checkout.enterDeliveryAddressPrompt", "Enter your delivery address above to view available shipping methods.")}
                  </div>
                `
              : nothing}

            <!-- Shipping API error -->
            ${!s.isShippingLoading && s.shippingError
              ? html`
                  <div role="alert" class="checkout-notice checkout-notice--error">
                    ${noticeIcons.error}
                    <div>
                      <p>${s.shippingError}</p>
                      <button
                        type="button"
                        @click=${() => void this.engine.recalculateShipping()}
                        class="mt-1.5 text-sm font-semibold underline hover:no-underline"
                      >
                        ${this.engine.t("checkout.tryAgain", "Try again")}
                      </button>
                    </div>
                  </div>
                `
              : nothing}

            <!-- Stock / availability alerts -->
            ${!s.isShippingLoading && stockErrors.length > 0
              ? this._renderItemIssues(
                  this.engine.t("checkout.outOfStockHeading", "Some items are out of stock or unavailable"),
                  stockErrors,
                )
              : nothing}

            <!-- Item unshippable alerts -->
            ${!s.isShippingLoading && shippingErrors.length > 0
              ? this._renderItemIssues(
                  this.engine.t("checkout.cannotShipHeading", "Some items cannot ship to this address"),
                  shippingErrors,
                )
              : nothing}

            <!-- Multi-warehouse info banner -->
            ${!s.isShippingLoading && s.shippingGroups.length > 1
              ? html`
                  <div class="checkout-notice checkout-notice--info">
                    ${noticeIcons.info}
                    <p>
                      ${this.engine.t(
                        "checkout.multiWarehouseBanner",
                        "Your order will ship in {0} separate shipments with individual tracking.",
                        s.shippingGroups.length,
                      )}
                    </p>
                  </div>
                `
              : nothing}

            ${!s.isShippingLoading && !s.shippingError && hasMissingGroupOptions
              ? html`
                  <div role="alert" class="checkout-notice checkout-notice--error">
                    ${noticeIcons.error}
                    <p>${this.engine.t("checkout.noShippingForPartOfOrder", "No shipping methods are available for part of your order to this destination.")}</p>
                  </div>
                `
              : nothing}

            <!-- Shipment groups (kept visible even when a selection error banner is displayed) -->
            ${s.shippingGroups.length > 0
              ? html`
                  <div class="space-y-6">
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

  /** Submit-blocking message that belongs to this section (shown next to what the shopper must fix). */
  private _renderScopedError(message: string): TemplateResult | typeof nothing {
    if (!message) return nothing;
    return html`
      <div role="alert" tabindex="-1" data-checkout-error-anchor class="checkout-notice checkout-notice--error">
        ${noticeIcons.error}
        <p class="font-medium">${message}</p>
      </div>
    `;
  }

  private _renderItemIssues(heading: string, errors: BasketErrorDto[]): TemplateResult {
    return html`
      <div role="alert" class="checkout-notice checkout-notice--warning">
        ${noticeIcons.warning}
        <div>
          <p class="font-semibold">${heading}</p>
          <ul class="mt-1.5 space-y-1 text-[0.8125rem]">
            ${errors.map((err) => html`<li>${err.message}</li>`)}
          </ul>
        </div>
      </div>
    `;
  }

  private _renderShippingGroup(
    group: ShippingGroupDto,
    index: number,
    totalGroups: number,
  ): TemplateResult {
    const s = this.engine.state;
    const selectedKey = s.shippingSelections[group.groupId] ?? "";
    const showGroupHeader = totalGroups > 1;
    const lastIndex = group.shippingOptions.length - 1;

    return html`
      <div>
        ${showGroupHeader
          ? html`
              <div class="mb-2.5">
                <p class="text-sm font-semibold text-gray-900">
                  ${this.engine.t("checkout.shipmentOf", "Shipment {0} of {1}", index + 1, totalGroups)}
                  ${group.groupName ? html`<span class="font-normal text-gray-500"> — ${group.groupName}</span>` : nothing}
                </p>
                <div class="mt-1.5 flex flex-wrap gap-1.5">
                  ${group.lineItems.map(
                    (item) => html`
                      <span class="checkout-badge font-medium">
                        ${item.productRootName || item.name}${item.quantity > 1 ? ` × ${item.quantity}` : ""}
                      </span>
                    `,
                  )}
                </div>
              </div>
            `
          : nothing}

        ${group.rateError
          ? html`<p class="checkout-field-hint !text-amber-700 !mt-0 mb-2">${group.rateError}</p>`
          : nothing}

        ${group.shippingOptions.length === 0
          ? html`
              <div role="alert" class="checkout-notice checkout-notice--error">
                ${noticeIcons.error}
                <p>${this.engine.t("checkout.noShippingForShipment", "No shipping methods are available for this shipment.")}</p>
              </div>
            `
          : html`
              <div
                class="checkout-choice-group"
                role=${group.shippingOptions.length === 1 ? "group" : "radiogroup"}
                aria-label=${showGroupHeader && group.groupName
                  ? group.groupName
                  : this.engine.t("checkout.shippingMethods", "Shipping methods")}
              >
                ${group.shippingOptions.map((option, optionIndex) => {
                  const isLast = optionIndex === lastIndex;
                  // The date picker belongs to the selected method, so it opens directly beneath that row.
                  const hasDatePanel = option.selectionKey === selectedKey && option.allowsDeliveryDateSelection;
                  return html`
                    ${this._renderOptionRow(
                      group.groupId,
                      option,
                      selectedKey,
                      optionIndex === 0,
                      isLast && !hasDatePanel,
                      group.shippingOptions.length === 1,
                    )}
                    ${hasDatePanel ? this._renderDeliveryDatePicker(group.groupId, option, isLast) : nothing}
                  `;
                })}
              </div>
            `}
      </div>
    `;
  }

  private _renderOptionRow(
    groupId: string,
    option: CheckoutShippingOptionDto,
    selectedKey: string,
    isFirst: boolean,
    isLast: boolean,
    isOnlyOption: boolean,
  ): TemplateResult {
    const isSelected = selectedKey === option.selectionKey;
    // A lone method is stated rather than offered: no radio, nothing that looks (de)selectable. The radio
    // stays if that method is somehow not the active selection, so it can always be chosen.
    const isStatic = isOnlyOption && isSelected;
    const edgeClasses = `${isFirst ? "checkout-choice--first" : ""} ${isLast ? "checkout-choice--last" : ""}`;
    const body = html`
        <div class="flex-1 min-w-0">
          <div class="flex flex-wrap items-center gap-x-2 gap-y-1">
            <span class="checkout-choice-title">${option.name}</span>
            ${option.isNextDay
              ? html`<span class="checkout-badge checkout-badge--success">${this.engine.t("checkout.nextDay", "Next Day")}</span>`
              : nothing}
          </div>
          ${option.deliveryDescription
            ? html`<p class="checkout-choice-description">${option.deliveryDescription}</p>`
            : nothing}
          ${option.isFallbackRate
            ? html`<p class="checkout-choice-description !text-amber-700">${this.engine.t("checkout.estimatedCarrierRate", "Estimated carrier rate (confirmed at payment)")}</p>`
            : nothing}
        </div>
        <span class="checkout-choice-price ${option.cost === 0 ? "checkout-text-success" : ""}">
          ${option.cost === 0 ? this.engine.t("checkout.free", "FREE") : option.formattedCost}
        </span>
    `;

    if (isStatic) {
      return html`<div class="checkout-choice checkout-choice--static ${edgeClasses}">${body}</div>`;
    }

    return html`
      <label class="checkout-choice ${isSelected ? "checkout-choice--selected" : ""} ${edgeClasses}">
        <input
          type="radio"
          autocomplete="off"
          name="shipping-${groupId}"
          .value=${option.selectionKey}
          .checked=${isSelected}
          @change=${() => void this.engine.selectShippingOption(groupId, option)}
        />
        ${body}
      </label>
    `;
  }

  private _renderDeliveryDatePicker(
    groupId: string,
    option: CheckoutShippingOptionDto,
    isLast: boolean,
  ): TemplateResult {
    const s = this.engine.state;
    const constraints = buildDeliveryDateConstraints(option);
    const chosenDate = s.deliveryDates[groupId] ?? "";
    const dateError = s.errors[`deliveryDate.${groupId}`];

    return html`
      <div class="checkout-choice-panel ${isLast ? "checkout-choice--last" : ""} checkout-animate-slide-down">
        <div class="flex flex-wrap items-center gap-x-3 gap-y-2">
          <div class="flex-1 min-w-[14rem]">
            ${renderTextField({
              id: `delivery-date-${groupId}`,
              type: "date",
              label: option.isDeliveryDateGuaranteed
                ? this.engine.t("checkout.guaranteedDeliveryDate", "Guaranteed delivery date")
                : this.engine.t("checkout.preferredDeliveryDate", "Preferred delivery date"),
              optionalText: this.engine.t("checkout.optional", "optional"),
              value: chosenDate,
              min: constraints.minDate,
              max: constraints.maxDate ?? undefined,
              error: dateError,
              onInput: () => undefined,
              onChange: (e: Event) => void this.engine.selectDeliveryDate(groupId, (e.target as HTMLInputElement).value),
            })}
          </div>
          <span class="checkout-badge flex-shrink-0 ${option.isDeliveryDateGuaranteed ? "checkout-badge--success" : ""}">
            ${option.isDeliveryDateGuaranteed
              ? this.engine.t("checkout.guaranteed", "Guaranteed")
              : this.engine.t("checkout.estimated", "Estimated")}
          </span>
        </div>
      </div>
    `;
  }
}

declare global {
  interface HTMLElementTagNameMap {
    "merchello-shipping-section": MerchelloShippingSectionElement;
  }
}
