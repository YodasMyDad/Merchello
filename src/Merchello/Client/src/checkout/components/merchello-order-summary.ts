import { html, nothing, type TemplateResult } from "lit";
import { customElement, property } from "lit/decorators.js";
import type { CheckoutEngine } from "../engine/checkout-engine.js";
import type { CheckoutLineItemDto, UpsellSuggestionDto } from "../types/checkout.types.js";
import { formatCurrency, formatCustomPropertyValue, getEffectiveDiscount } from "../utils/formatting.js";
import { buildUpsellElementStyle } from "../utils/security.js";
import { formatCheckoutRecurringCadence } from "../utils/subscription-cadence.js";
import { describeCheckoutRenewal } from "../utils/subscription-renewal.js";
import { selectChevronIcon } from "./form-fields.js";
import { LightDomElement } from "./light-dom-element.js";

function isProductOrCustomLine(item: CheckoutLineItemDto): boolean {
  return (
    item.lineItemType === 0 ||
    item.lineItemType === 1 ||
    item.lineItemType === 5 ||
    item.lineItemType === "Product" ||
    item.lineItemType === "Custom" ||
    item.lineItemType === "GiftCard"
  );
}

function isAddonLine(item: CheckoutLineItemDto): boolean {
  return item.lineItemType === 4 || item.lineItemType === "Addon";
}

@customElement("merchello-order-summary")
export class MerchelloOrderSummaryElement extends LightDomElement {
  @property({ attribute: false })
  public engine!: CheckoutEngine;

  public override updated(): void {
    if (!this.engine) return;
    const s = this.engine.state;
    const isSummaryVisible =
      (typeof window !== "undefined" && window.innerWidth >= 1024) || s.isMobileSummaryExpanded;
    if (s.upsells.inline.length > 0 && !s.isInlineUpsellsCollapsed && isSummaryVisible) {
      this.engine.markUpsellSurfaceVisible("inline");
    }
  }

  protected override render(): TemplateResult | typeof nothing {
    if (!this.engine) return nothing;
    const s = this.engine.state;
    const b = s.basket;
    const symbol = b.displayCurrencySymbol || b.currencySymbol || "";
    const decimals = s.currencyDecimalPlaces;
    const locale = s.culture;

    const productItems = b.lineItems.filter(isProductOrCustomLine);
    const addonItems = b.lineItems.filter(isAddonLine);

    const formattedSubTotal = b.displayPricesIncTax
      ? b.formattedTaxInclusiveDisplaySubTotal || formatCurrency(b.taxInclusiveDisplaySubTotal, symbol, decimals, locale)
      : b.formattedDisplaySubTotal || formatCurrency(b.displaySubTotal, symbol, decimals, locale);

    const effectiveDiscount = getEffectiveDiscount(
      b.displayPricesIncTax,
      b.taxInclusiveDisplayDiscount,
      b.displayDiscount,
    );
    const formattedDiscount = b.displayPricesIncTax && b.taxInclusiveDisplayDiscount > 0
      ? b.formattedTaxInclusiveDisplayDiscount || formatCurrency(b.taxInclusiveDisplayDiscount, symbol, decimals, locale)
      : b.formattedDisplayDiscount || formatCurrency(effectiveDiscount, symbol, decimals, locale);

    const formattedTotal = b.formattedDisplayTotal || formatCurrency(b.displayTotal, symbol, decimals, locale);
    const formattedRemainingDue =
      s.appliedGiftCards.length > 0
        ? s.formattedRemainingBalanceDue || formatCurrency(s.remainingBalanceDue, symbol, decimals, locale)
        : formattedTotal;
    const formattedTax = b.formattedDisplayTax || formatCurrency(b.displayTax, symbol, decimals, locale);
    const formattedShipping = b.formattedDisplayShipping || formatCurrency(b.displayShipping, symbol, decimals, locale);
    const displayPaymentFee = b.displayPaymentFee ?? b.paymentFee ?? 0;
    const formattedPaymentFee =
      b.formattedDisplayPaymentFee ||
      b.formattedPaymentFee ||
      formatCurrency(displayPaymentFee, symbol, decimals, locale);
    const displayAdjustmentsAfterTax = b.displayAdjustmentsAfterTax ?? b.adjustmentsAfterTax ?? 0;
    const formattedAdjustmentsAfterTax =
      b.formattedDisplayAdjustmentsAfterTax ||
      b.formattedAdjustmentsAfterTax ||
      formatCurrency(displayAdjustmentsAfterTax, symbol, decimals, locale);

    return html`
      <div class="-mx-4 lg:mx-0 checkout-summary-bg lg:bg-transparent">
        <!-- Mobile Top Collapsible Order Summary Header (with live Total!) -->
        <button
          type="button"
          @click=${() => this.engine.toggleMobileSummary()}
          aria-expanded=${s.isMobileSummaryExpanded ? "true" : "false"}
          aria-controls="order-summary-content"
          class="lg:hidden w-full px-4 py-4 flex items-center justify-between gap-3 checkout-touch-target checkout-summary-bg border-b border-gray-200 focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-inset focus-visible:ring-accent"
        >
          <span class="flex items-center gap-2 text-accent text-sm font-medium min-w-0">
            <svg class="w-5 h-5 flex-shrink-0" fill="none" stroke="currentColor" viewBox="0 0 24 24" aria-hidden="true">
              <path stroke-linecap="round" stroke-linejoin="round" stroke-width="2" d="M16 11V7a4 4 0 00-8 0v4M5 9h14l1 12H4L5 9z"></path>
            </svg>
            <span class="truncate">
              ${s.isMobileSummaryExpanded
                ? this.engine.t("checkout.hideOrderSummary", "Hide order summary")
                : this.engine.t("checkout.showOrderSummary", "Show order summary")}
            </span>
            <svg
              class="w-4 h-4 flex-shrink-0 transition-transform duration-200 ${s.isMobileSummaryExpanded ? "rotate-180" : ""}"
              fill="none"
              stroke="currentColor"
              viewBox="0 0 24 24"
              aria-hidden="true"
            >
              <path stroke-linecap="round" stroke-linejoin="round" stroke-width="2" d="M19 9l-7 7-7-7"></path>
            </svg>
          </span>
          <span class="text-lg font-semibold text-gray-900 flex-shrink-0">${formattedRemainingDue}</span>
        </button>

        <!-- Order Summary Body -->
        <div
          id="order-summary-content"
          class="${s.isMobileSummaryExpanded ? "block" : "hidden"} lg:block"
        >
          <div class="px-4 pt-5 pb-6 lg:p-0 space-y-5 border-b border-gray-200 lg:border-b-0">
            <!-- Line Items -->
            <div class="space-y-4">
              ${productItems.map((item) => this._renderLineItem(item, addonItems, symbol, decimals))}
            </div>

            <!-- Inline Upsells -->
            ${s.upsells.inline.length > 0 ? this._renderInlineUpsells(s.upsells.inline) : nothing}

            <!-- 1-Click Account Store Credit -->
            ${s.availableStoreCredit && s.availableStoreCredit.totalBalance > 0
              ? html`
                  <div
                    class="rounded-xl border border-gray-200 p-3.5 space-y-2"
                    style="background-color: color-mix(in srgb, var(--color-primary) 5%, var(--checkout-surface)); border-color: color-mix(in srgb, var(--color-primary) 24%, var(--checkout-border));"
                    data-testid="checkout-store-credit-box"
                  >
                    <div class="flex items-center justify-between gap-3">
                      <div class="min-w-0">
                        <div class="text-xs font-semibold uppercase tracking-wide text-gray-600">
                          ${this.engine.t("checkout.storeCredit", "Store credit")}
                        </div>
                        <div class="text-sm font-medium text-gray-900">
                          ${s.availableStoreCredit.isApplied
                            ? this.engine.t(
                                "checkout.storeCreditAppliedSummary",
                                "{0} applied from {1} available",
                                s.availableStoreCredit.formattedAppliedAmount,
                                s.availableStoreCredit.formattedTotalBalance,
                              )
                            : this.engine.t(
                                "checkout.storeCreditAvailableBalance",
                                "{0} available on your account",
                                s.availableStoreCredit.formattedTotalBalance,
                              )}
                        </div>
                      </div>
                      ${s.availableStoreCredit.isApplied
                        ? html`
                            <button
                              type="button"
                              @click=${() => void this.engine.removeStoreCredit()}
                              ?disabled=${s.isApplyingStoreCredit}
                              class="checkout-button-secondary flex-shrink-0 rounded-lg px-3 py-1.5 text-xs font-semibold disabled:opacity-50 focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-accent"
                            >
                              ${s.isApplyingStoreCredit
                                ? this.engine.t("checkout.removing", "Removing...")
                                : this.engine.t("checkout.removeStoreCredit", "Remove")}
                            </button>
                          `
                        : html`
                            <button
                              type="button"
                              @click=${() => void this.engine.applyStoreCredit()}
                              ?disabled=${s.isApplyingStoreCredit || !s.availableStoreCredit.canApply}
                              class="checkout-button-primary flex-shrink-0 rounded-lg px-3 py-1.5 text-xs font-semibold disabled:opacity-50 focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-accent"
                            >
                              ${s.isApplyingStoreCredit
                                ? this.engine.t("checkout.applying", "Applying...")
                                : this.engine.t("checkout.applyStoreCredit", "Apply Store Credit")}
                            </button>
                          `}
                    </div>
                    ${!s.availableStoreCredit.canApply && s.availableStoreCredit.unavailableReason
                      ? html`<p class="text-xs text-gray-600">${s.availableStoreCredit.unavailableReason}</p>`
                      : nothing}
                    ${s.storeCreditError
                      ? html`<p role="alert" class="checkout-error">${s.storeCreditError}</p>`
                      : nothing}
                    ${s.storeCreditSuccess
                      ? html`<p role="status" class="text-xs checkout-text-success">${s.storeCreditSuccess}</p>`
                      : nothing}
                  </div>
                `
              : nothing}

            <!-- Unified Discount Code / Gift Card Input -->
            ${s.hasActiveCodeDiscounts || s.showGiftCardInput
              ? (() => {
                  const promoInputLabel =
                    s.hasActiveCodeDiscounts && s.showGiftCardInput
                      ? this.engine.t("checkout.discountCode", "Discount or gift card code")
                      : s.hasActiveCodeDiscounts
                        ? this.engine.t("cart.discountCodePlaceholder", "Discount code")
                        : this.engine.t("checkout.giftCardCode", "Gift card code");
                  const isBusy = s.isApplyingDiscount || s.isApplyingGiftCard;
                  const errorMsg = s.discountError || s.giftCardError;
                  const successMsg = s.discountSuccess || s.giftCardSuccess;
                  return html`
                    <div class="space-y-2">
                      <div class="flex flex-wrap sm:flex-nowrap gap-2">
                        <div class="flex-1 min-w-[10rem]">
                          <label for="checkout-discount-code" class="sr-only">${promoInputLabel}</label>
                          <input
                            id="checkout-discount-code"
                            type="text"
                            .value=${s.discountCodeInput}
                            @input=${(e: Event) =>
                              this.engine.setDiscountCodeInput((e.target as HTMLInputElement).value)}
                            @keydown=${(e: KeyboardEvent) => {
                              if (e.key === "Enter") {
                                e.preventDefault();
                                void this.engine.applyPromoCode();
                              }
                            }}
                            ?disabled=${isBusy}
                            placeholder=${promoInputLabel}
                            autocomplete="off"
                            autocapitalize="characters"
                            spellcheck="false"
                            enterkeyhint="done"
                            aria-invalid=${errorMsg ? "true" : "false"}
                            aria-describedby=${errorMsg ? "checkout-discount-error" : nothing}
                            class="checkout-input-compact"
                          />
                        </div>
                        ${s.showGiftCardInput && s.showGiftCardPinInput
                          ? html`
                              <div class="w-24 flex-shrink-0">
                                <label for="checkout-gift-card-pin" class="sr-only">
                                  ${this.engine.t("checkout.pinOptional", "PIN (optional)")}
                                </label>
                                <input
                                  id="checkout-gift-card-pin"
                                  type="text"
                                  .value=${s.giftCardPinInput}
                                  @input=${(e: Event) =>
                                    this.engine.setGiftCardPinInput((e.target as HTMLInputElement).value)}
                                  @keydown=${(e: KeyboardEvent) => {
                                    if (e.key === "Enter") {
                                      e.preventDefault();
                                      void this.engine.applyPromoCode();
                                    }
                                  }}
                                  ?disabled=${isBusy}
                                  placeholder=${this.engine.t("checkout.pin", "PIN")}
                                  autocomplete="off"
                                  inputmode="numeric"
                                  enterkeyhint="done"
                                  class="checkout-input-compact"
                                />
                              </div>
                            `
                          : nothing}
                        <button
                          type="button"
                          @click=${() => void this.engine.applyPromoCode()}
                          ?disabled=${!s.discountCodeInput.trim() || isBusy}
                          class="checkout-button-apply"
                        >
                          ${isBusy
                            ? this.engine.t("checkout.applying", "Applying...")
                            : this.engine.t("checkout.apply", "Apply")}
                        </button>
                      </div>
                      ${s.showGiftCardInput
                        ? html`
                            <div>
                              <button
                                type="button"
                                id="checkout-gift-card-pin-toggle"
                                @click=${() => this.engine.toggleGiftCardPinInput()}
                                aria-expanded=${s.showGiftCardPinInput ? "true" : "false"}
                                class="text-xs text-gray-500 hover:text-gray-900 underline underline-offset-2 focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-accent rounded"
                              >
                                ${s.showGiftCardPinInput
                                  ? this.engine.t("checkout.hideGiftCardPin", "Hide gift card PIN")
                                  : this.engine.t("checkout.haveGiftCardPin", "Have a gift card PIN?")}
                              </button>
                            </div>
                          `
                        : nothing}
                      ${errorMsg
                        ? html`<p id="checkout-discount-error" role="alert" class="checkout-error">${errorMsg}</p>`
                        : nothing}
                      ${successMsg
                        ? html`<p role="status" class="text-[0.8125rem] checkout-text-success">${successMsg}</p>`
                        : nothing}
                    </div>
                  `;
                })()
              : nothing}

            <!-- Discount Warnings Banner -->
            ${s.discountWarnings.length > 0
              ? html`
                  <div
                    role="status"
                    class="checkout-notice checkout-notice--warning justify-between !text-[0.8125rem]"
                  >
                    <div class="space-y-1">
                      ${s.discountWarnings.map((warning) => html`<p>${warning}</p>`)}
                    </div>
                    <button
                      type="button"
                      @click=${() => this.engine.dismissDiscountWarnings()}
                      aria-label=${this.engine.t("checkout.dismissDiscountWarning", "Dismiss discount warning")}
                      class="text-amber-700 hover:text-amber-950 flex-shrink-0 -m-2 p-2 rounded-md focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-accent"
                    >
                      <svg class="w-4 h-4" fill="none" stroke="currentColor" viewBox="0 0 24 24" aria-hidden="true">
                        <path stroke-linecap="round" stroke-linejoin="round" stroke-width="2" d="M6 18L18 6M6 6l12 12"></path>
                      </svg>
                    </button>
                  </div>
                `
              : nothing}

            <!-- Applied Discounts & Gift Cards (unified chip list) -->
            ${b.appliedDiscounts.length > 0 || s.appliedGiftCards.length > 0
              ? html`
                  <div class="flex flex-wrap gap-2">
                    ${b.appliedDiscounts.map(
                      (discount) => html`
                        <span class="inline-flex items-center gap-1.5 rounded-lg bg-gray-200 px-2.5 py-1.5 text-xs font-medium text-gray-800">
                          <svg class="w-3.5 h-3.5 text-gray-500" fill="none" stroke="currentColor" viewBox="0 0 24 24" aria-hidden="true">
                            <path stroke-linecap="round" stroke-linejoin="round" stroke-width="2" d="M7 7h.01M7 3h5c.512 0 1.024.195 1.414.586l7 7a2 2 0 010 2.828l-7 7a2 2 0 01-2.828 0l-7-7A1.994 1.994 0 013 12V7a4 4 0 014-4z"></path>
                          </svg>
                          <span>${discount.code || discount.name}</span>
                          ${discount.amount > 0 && discount.formattedAmount
                            ? html`<span class="checkout-text-success font-semibold">-${discount.formattedAmount}</span>`
                            : nothing}
                          ${discount.isAutomatic
                            ? html`<span class="text-[10px] uppercase tracking-wide text-gray-500">(${this.engine.t("checkout.auto", "Auto")})</span>`
                            : html`
                                <button
                                  type="button"
                                  @click=${() => void this.engine.removeDiscount(discount.id)}
                                  ?disabled=${s.removingDiscountId === discount.id}
                                  aria-label=${this.engine.t("checkout.removeDiscountAria", "Remove discount {0}", discount.code || discount.name)}
                                  class="-my-1.5 -me-2 p-1.5 rounded-md text-gray-500 hover:text-gray-900 disabled:opacity-40 focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-accent"
                                >
                                  <svg class="w-3.5 h-3.5" fill="none" stroke="currentColor" viewBox="0 0 24 24" aria-hidden="true">
                                    <path stroke-linecap="round" stroke-linejoin="round" stroke-width="2" d="M6 18L18 6M6 6l12 12"></path>
                                  </svg>
                                </button>
                              `}
                        </span>
                      `,
                    )}
                    ${s.appliedGiftCards.map(
                      (gc) => {
                        const isCredit = Boolean(gc.isStoreCredit || gc.cardType === "StoreCredit");
                        return html`
                          <span class="inline-flex items-center gap-1.5 rounded-lg bg-emerald-50 border border-emerald-200 px-2.5 py-1.5 text-xs font-medium text-emerald-900">
                            <span>
                              ${isCredit
                                ? this.engine.t("checkout.storeCreditMaskedLabel", "Store Credit {0}", gc.maskedCode)
                                : this.engine.t("checkout.giftCardMaskedLabel", "Gift Card {0}", gc.maskedCode)}
                            </span>
                            <span class="font-semibold">-${gc.formattedAppliedAmount}</span>
                            <button
                              type="button"
                              @click=${() => void this.engine.removeGiftCard(gc.giftCardId)}
                              ?disabled=${s.removingGiftCardId === gc.giftCardId}
                              aria-label=${isCredit
                                ? this.engine.t("checkout.removeStoreCreditAria", "Remove store credit {0}", gc.maskedCode)
                                : this.engine.t("checkout.removeGiftCardAria", "Remove gift card {0}", gc.maskedCode)}
                              class="-my-1.5 -me-2 p-1.5 rounded-md text-emerald-700 hover:text-emerald-950 disabled:opacity-40 focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-accent"
                            >
                              <svg class="w-3.5 h-3.5" fill="none" stroke="currentColor" viewBox="0 0 24 24" aria-hidden="true">
                                <path stroke-linecap="round" stroke-linejoin="round" stroke-width="2" d="M6 18L18 6M6 6l12 12"></path>
                              </svg>
                            </button>
                          </span>
                        `;
                      },
                    )}
                  </div>
                `
              : nothing}

            <!-- Totals Breakdown -->
            <div class="border-t border-gray-200 pt-5 space-y-2.5 text-sm">
              <div class="flex justify-between">
                <span class="text-gray-600">${this.engine.t("checkout.subtotal", "Subtotal")}</span>
                <span class="font-medium text-gray-900">${formattedSubTotal}</span>
              </div>

              ${effectiveDiscount > 0
                ? html`
                    <div class="flex justify-between">
                      <span class="text-gray-600">${this.engine.t("checkout.discount", "Discount")}</span>
                      <span class="font-medium checkout-text-success">-${formattedDiscount}</span>
                    </div>
                  `
                : nothing}

              ${s.requiresShipping || b.displayShipping > 0
                ? html`
                    <div class="flex justify-between">
                      <span class="text-gray-600">
                        ${this.engine.isLocalPickup
                          ? this.engine.t("checkout.localPickup", "Local pickup")
                          : this.engine.t("checkout.shipping", "Shipping")}
                      </span>
                      ${b.displayShipping > 0
                        ? html`<span class="font-medium text-gray-900">${formattedShipping}</span>`
                        : this.engine.allShippingSelected
                          ? html`<span class="font-semibold checkout-text-success">${this.engine.t("checkout.free", "FREE")}</span>`
                          : html`<span class="text-[0.8125rem] text-gray-500">
                              ${this.engine.isLocalPickup
                                ? this.engine.t("checkout.selectPickupLocation", "Select pickup location")
                                : this.engine.t("checkout.enterShippingAddress", "Enter shipping address")}
                            </span>`}
                    </div>
                  `
                : nothing}

              ${displayPaymentFee > 0
                ? html`
                    <div class="flex justify-between">
                      <span class="text-gray-600">${this.engine.t("checkout.paymentFee", "Payment fee")}</span>
                      <span class="font-medium text-gray-900">${formattedPaymentFee}</span>
                    </div>
                  `
                : nothing}

              ${!b.displayPricesIncTax
                ? html`
                    <div>
                      <div class="flex justify-between">
                        <span class="text-gray-600" title=${b.isTaxEstimated && b.taxEstimationReason ? b.taxEstimationReason : nothing}>
                          ${b.isTaxEstimated
                            ? this.engine.t("checkout.estimatedTax", "Estimated tax")
                            : this.engine.t("checkout.tax", "Tax")}
                        </span>
                        <span class="font-medium text-gray-900">${formattedTax}</span>
                      </div>
                      ${b.isTaxEstimated && b.taxEstimationReason
                        ? html`<p class="text-[11px] text-gray-500 mt-0.5">${b.taxEstimationReason}</p>`
                        : nothing}
                    </div>
                  `
                : nothing}

              ${displayAdjustmentsAfterTax !== 0
                ? html`
                    <div class="flex justify-between" data-testid="checkout-adjustments-row">
                      <span class="text-gray-600">${this.engine.t("checkout.adjustments", "Adjustments")}</span>
                      <span class="font-medium text-gray-900">${formattedAdjustmentsAfterTax}</span>
                    </div>
                  `
                : nothing}

              ${s.appliedGiftCards.length > 0 && s.giftCardTotal > 0
                ? (() => {
                    const hasCredit = s.appliedGiftCards.some((g) => Boolean(g.isStoreCredit || g.cardType === "StoreCredit"));
                    const hasStandard = s.appliedGiftCards.some((g) => !(g.isStoreCredit || g.cardType === "StoreCredit"));
                    const creditLineLabel =
                      hasCredit && hasStandard
                        ? this.engine.t("checkout.giftCardsAndStoreCredit", "Gift cards & store credit")
                        : hasCredit
                          ? this.engine.t("checkout.storeCredit", "Store credit")
                          : this.engine.t("checkout.giftCards", "Gift cards");
                    return html`
                      <div class="flex justify-between">
                        <span class="text-gray-600">${creditLineLabel}</span>
                        <span class="font-medium text-emerald-700">-${s.formattedGiftCardTotal || formatCurrency(s.giftCardTotal, symbol, decimals, locale)}</span>
                      </div>
                    `;
                  })()
                : nothing}

              <div class="flex justify-between items-baseline pt-4 border-t border-gray-200">
                <span class="text-lg font-semibold text-gray-900">
                  ${s.appliedGiftCards.length > 0
                    ? this.engine.t("checkout.remainingDue", "Remaining due")
                    : this.engine.hasSubscriptionItems
                      ? this.engine.t("checkout.dueToday", "Due today")
                      : this.engine.t("checkout.total", "Total")}
                </span>
                <div class="text-end">
                  ${b.displayCurrencyCode
                    ? html`<span class="text-xs font-medium text-gray-500 me-1.5">${b.displayCurrencyCode}</span>`
                    : nothing}
                  <span class="text-2xl font-semibold text-gray-900">
                    ${formattedRemainingDue}
                  </span>
                </div>
              </div>

              ${this.engine.hasSubscriptionItems
                ? html`
                    <div class="rounded-lg bg-gray-100 border border-gray-200 px-3 py-2.5 text-[0.8125rem] text-gray-700 space-y-1">
                      <div class="font-semibold">${this.engine.t("checkout.recurringCharges", "Recurring charges")}</div>
                      ${this.engine.subscriptionLineItems.map(
                        (sub) => {
                          const cadence = formatCheckoutRecurringCadence(
                            sub.subscriptionBillingInterval,
                            sub.subscriptionBillingIntervalCount,
                            (k, fb, ...args) => this.engine.t(k, fb, ...args),
                          );
                          const renewal = describeCheckoutRenewal(
                            sub,
                            (k, fb, ...args) => this.engine.t(k, fb, ...args),
                            this.engine.selectedProviderAlias,
                          );
                          return html`
                            <div class="flex justify-between gap-2">
                              <span>
                                ${sub.productRootName || sub.name}${sub.sellingPlanName ? ` — ${sub.sellingPlanName}` : ""}
                                (${cadence}${(sub.subscriptionTrialDays ?? 0) > 0
                                  ? ` · ${this.engine.t("checkout.freeTrialDays", "{0}-day free trial", sub.subscriptionTrialDays!)}`
                                  : ""})
                                ${renewal.shippingNote
                                  ? html`<span class="block text-gray-500" data-testid="renewal-shipping-note">${renewal.shippingNote}</span>`
                                  : nothing}
                              </span>
                              <span class="font-medium">
                                ${renewal.amount || formatCurrency(sub.displayLineTotal, symbol, decimals, locale)}
                              </span>
                            </div>
                          `;
                        },
                      )}
                    </div>
                  `
                : nothing}

              ${productItems.some((item) => Boolean(item.isBackorder || item.isPreOrder))
                ? html`
                    <div
                      class="rounded-lg border px-3 py-2.5 text-xs leading-relaxed"
                      style="border-color: color-mix(in srgb, #8a6500 35%, transparent); background-color: color-mix(in srgb, #8a6500 10%, transparent); color: inherit;"
                      role="status"
                    >
                      ${this.engine.t(
                        "checkout.backorderOrderNotice",
                        "One or more items in your order are on backorder or pre-order and will ship as soon as stock arrives.",
                      )}
                    </div>
                  `
                : nothing}

              ${b.displayPricesIncTax && b.taxIncludedMessage
                ? html`<p class="text-xs text-gray-500 text-end">${b.taxIncludedMessage}</p>`
                : nothing}
            </div>
          </div>
        </div>
      </div>
    `;
  }

  private _renderLineItem(
    item: CheckoutLineItemDto,
    allAddons: CheckoutLineItemDto[],
    symbol: string,
    decimals: number,
  ): TemplateResult {
    const linkedAddons = allAddons.filter(
      (addon) =>
        (addon.parentLineItemId && addon.parentLineItemId === item.id) ||
        (!addon.parentLineItemId && addon.dependantLineItemSku === item.sku),
    );

    const linePrice =
      item.formattedDisplayLineTotalWithAddons ||
      item.formattedDisplayLineTotal ||
      formatCurrency(item.displayLineTotalWithAddons ?? item.displayLineTotal, symbol, decimals, this.engine.state.culture);

    return html`
      <div class="flex items-start gap-3.5">
        <div class="relative flex-shrink-0">
          <div class="w-16 h-16 rounded-lg border border-gray-200 bg-surface flex items-center justify-center overflow-hidden">
            ${item.imageUrl
              ? html`<img src=${item.imageUrl} alt=${item.productRootName || item.name} class="w-full h-full object-cover" />`
              : html`
                  <svg class="w-7 h-7 text-gray-400" fill="none" stroke="currentColor" viewBox="0 0 24 24" aria-hidden="true">
                    <path stroke-linecap="round" stroke-linejoin="round" stroke-width="1.5" d="M4 16l4.586-4.586a2 2 0 012.828 0L16 16m-2-2l1.586-1.586a2 2 0 012.828 0L20 14m-6-6h.01M6 20h12a2 2 0 002-2V6a2 2 0 00-2-2H6a2 2 0 00-2 2v12a2 2 0 002 2z"></path>
                  </svg>
                `}
          </div>
          <span
            class="absolute -top-2 -end-2 min-w-[1.375rem] h-[1.375rem] px-1.5 bg-gray-600 text-surface text-xs font-semibold rounded-full flex items-center justify-center"
            aria-hidden="true"
          >
            ${item.quantity}
          </span>
          <span class="sr-only">${this.engine.t("checkout.quantity", "Quantity")}: ${item.quantity}</span>
        </div>

        <div class="flex-1 min-w-0">
          <div class="flex flex-wrap items-center gap-1.5">
            <p class="text-sm font-medium text-gray-900 leading-snug">${item.productRootName || item.name}</p>
            ${item.isAutoAdded
              ? html`<span class="inline-flex items-center rounded-full bg-blue-50 px-2 py-0.5 text-[10px] font-medium text-blue-700 border border-blue-200">${this.engine.t("checkout.optionalAddOn", "Optional add-on")}</span>`
              : nothing}
            ${this._renderBackorderBadge(item)}
            ${item.isSubscription || item.sellingPlanName
              ? html`<span class="inline-flex items-center rounded-full px-2 py-0.5 text-[10px] font-medium border border-gray-200 text-gray-700" style="background-color: var(--checkout-surface-subtle);">
                  ${item.sellingPlanName || this.engine.t("checkout.subscriptionBadge", "Subscription")}
                </span>`
              : nothing}
          </div>
          ${item.isAutoAdded && item.autoAddedForProductName
            ? html`<p class="text-xs text-gray-500 mt-0.5">
                ${this.engine.t("checkout.autoAddedWith", "1 added automatically with {0}", item.autoAddedForProductName)}
              </p>`
            : nothing}
          ${item.isZeroUpfrontTrial &&
          (item.subscriptionTrialDays ?? 0) > 0 &&
          (item.formattedDisplayRecurringLineTotal || item.formattedDisplayRecurringUnitPrice)
            ? (() => {
                const recurringAmount =
                  item.formattedDisplayRecurringLineTotal || item.formattedDisplayRecurringUnitPrice || "";
                const cadence = formatCheckoutRecurringCadence(
                  item.subscriptionBillingInterval,
                  item.subscriptionBillingIntervalCount,
                  (k, fb, ...args) => this.engine.t(k, fb, ...args),
                );
                const recurringWithCadence = cadence ? `${recurringAmount} (${cadence})` : recurringAmount;
                return html`<p class="text-xs text-gray-600 mt-0.5">
                  ${this.engine.t(
                    "checkout.zeroUpfrontTrialLineSummary",
                    "{0}-day free trial, then {1}",
                    String(item.subscriptionTrialDays),
                    recurringWithCadence,
                  )}
                </p>`;
              })()
            : nothing}
          ${item.selectedOptions && item.selectedOptions.length > 0
            ? item.selectedOptions.map(
                (opt) => html`<p class="text-xs text-gray-500 mt-0.5">${opt.optionName}: ${opt.valueName}</p>`,
              )
            : nothing}
          ${item.customProperties && Object.keys(item.customProperties).length > 0
            ? Object.entries(item.customProperties).map(
                ([key, val]) =>
                  html`<p class="text-xs text-gray-500 mt-0.5">${key}: ${formatCustomPropertyValue(val, (k, fb, ...a) => this.engine.t(k, fb, ...a))}</p>`,
              )
            : nothing}
          ${linkedAddons.map(
            (addon) => html`
              <p class="text-xs text-gray-500 mt-0.5">
                + ${addon.name || addon.productRootName}
                (${addon.formattedDisplayUnitPriceWithAddons || addon.formattedDisplayUnitPrice || formatCurrency(addon.displayUnitPrice, symbol, decimals, this.engine.state.culture)})
              </p>
            `,
          )}
          ${this._canRemoveLineItem(item)
            ? html`
                <button
                  type="button"
                  ?disabled=${this.engine.state.removingLineItemId === item.id}
                  @click=${() => void this.engine.removeBasketLineItem(item.id)}
                  aria-label=${item.isAutoAdded
                    ? this.engine.t("checkout.removeOptionalAddOnAria", "Remove optional add-on {0}", item.productRootName || item.name)
                    : this.engine.t("checkout.removeItemAria", "Remove {0}", item.productRootName || item.name)}
                  class="mt-1 py-1 text-[0.8125rem] font-medium text-gray-600 hover:text-error underline disabled:opacity-40 rounded-sm focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-accent"
                >
                  ${this.engine.state.removingLineItemId === item.id
                    ? this.engine.t("checkout.removing", "Removing...")
                    : this.engine.t("checkout.remove", "Remove")}
                </button>
              `
            : nothing}
        </div>

        <div class="text-sm font-medium text-gray-900 flex-shrink-0">${linePrice}</div>
      </div>
    `;
  }

  private _formatUtcReleaseDate(iso?: string | null): string {
    if (!iso) return "";
    const parsed = new Date(iso);
    if (Number.isNaN(parsed.getTime())) return "";
    try {
      return parsed.toLocaleDateString(this.engine.state.culture || undefined, {
        year: "numeric",
        month: "short",
        day: "numeric",
        timeZone: "UTC",
      });
    } catch {
      return parsed.toISOString().slice(0, 10);
    }
  }

  private _renderBackorderBadge(item: CheckoutLineItemDto): TemplateResult | typeof nothing {
    if (!item.isPreOrder && !item.isBackorder) return nothing;
    const formattedDate = this._formatUtcReleaseDate(item.expectedReleaseDateUtc);
    const label = item.isPreOrder
      ? formattedDate
        ? this.engine.t("checkout.preOrderExpected", "Pre-Order — Expected {0}", formattedDate)
        : this.engine.t("checkout.preOrder", "Pre-Order")
      : formattedDate
        ? this.engine.t("checkout.backorderExpected", "Backorder — Expected {0}", formattedDate)
        : this.engine.t("checkout.availableOnBackorder", "Available on Backorder");

    return html`
      <span
        class="inline-flex items-center rounded-full px-2 py-0.5 text-[11px] font-semibold"
        style="background-color: #8a6500; color: #ffffff;"
      >
        ${label}
      </span>
    `;
  }

  private _canRemoveLineItem(item: CheckoutLineItemDto): boolean {
    if (item.isAutoAdded) {
      return true;
    }

    const errors = this.engine.state.basket.errors;
    if (errors.length === 0) {
      return false;
    }

    // Allow removing items that have stock/shipping errors (explicitly linked by lineItemId or matched by name/SKU,
    // or any item when the basket has unlinked stock/shipping errors so recovered shoppers are never trapped).
    const availabilityErrors = errors.filter((e) => e.isStockError || e.isShippingError);
    if (availabilityErrors.length === 0) {
      return false;
    }

    const hasExplicitMatches = availabilityErrors.some((e) => Boolean(e.relatedLineItemId));
    if (hasExplicitMatches) {
      return availabilityErrors.some((e) => e.relatedLineItemId === item.id);
    }

    return true;
  }

  private _renderInlineUpsells(suggestions: UpsellSuggestionDto[]): TemplateResult | typeof nothing {
    const visibleSuggestions = suggestions.filter(
      (u) => u.products.length > 0 || Boolean(u.message?.trim()),
    );
    if (visibleSuggestions.length === 0) {
      return nothing;
    }

    const s = this.engine.state;
    const primaryHeading =
      visibleSuggestions.length === 1
        ? visibleSuggestions[0].heading || this.engine.t("checkout.youMightAlsoLike", "You might also like")
        : this.engine.t("checkout.recommendedForYou", "Recommended for you");
    const singleHeadingStyle =
      visibleSuggestions.length === 1
        ? buildUpsellElementStyle(visibleSuggestions[0].displayStyles?.checkoutInline?.heading)
        : "";

    return html`
      <div class="border-t border-gray-200 pt-4">
        <button
          type="button"
          aria-expanded=${!s.isInlineUpsellsCollapsed ? "true" : "false"}
          aria-controls="checkout-inline-upsells"
          @click=${() => this.engine.toggleInlineUpsells()}
          class="w-full flex items-center justify-between py-1 text-xs font-semibold uppercase tracking-wider text-gray-600 mb-2 rounded-sm focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-accent"
        >
          <span style=${singleHeadingStyle || nothing}>${primaryHeading}</span>
          <span>${s.isInlineUpsellsCollapsed ? this.engine.t("checkout.show", "Show") : this.engine.t("checkout.hide", "Hide")}</span>
        </button>

        ${!s.isInlineUpsellsCollapsed
          ? html`
              <div id="checkout-inline-upsells" class="space-y-3">
                ${visibleSuggestions.map((suggestion) => {
                  const surface = suggestion.displayStyles?.checkoutInline;
                  const containerStyle = buildUpsellElementStyle(surface?.container);
                  const headingStyle = buildUpsellElementStyle(surface?.heading);
                  const messageStyle = buildUpsellElementStyle(surface?.message);
                  const cardStyle = buildUpsellElementStyle(surface?.productCard);
                  const nameStyle = buildUpsellElementStyle(surface?.productName);
                  const priceStyle = buildUpsellElementStyle(surface?.productPrice);
                  const selectStyle = buildUpsellElementStyle(surface?.variantSelector);
                  const buttonStyle = buildUpsellElementStyle(surface?.button);

                  return html`
                    <div class="space-y-2 ${containerStyle ? "p-2.5 rounded-lg" : ""}" style=${containerStyle || nothing}>
                      ${visibleSuggestions.length > 1 && suggestion.heading
                        ? html`<p class="text-xs font-semibold text-gray-800" style=${headingStyle || nothing}>${suggestion.heading}</p>`
                        : nothing}
                      ${suggestion.message
                        ? html`
                            <p
                              class="rounded-lg border border-blue-100 bg-blue-50/70 px-3 py-2 text-xs text-blue-900"
                              style=${messageStyle || nothing}
                            >
                              ${suggestion.message}
                            </p>
                          `
                        : nothing}
                      ${suggestion.products.map((product) => {
                        const isAdded =
                          Boolean(this.engine.findMatchingBasketLineItem(product)) ||
                          s.addedUpsellRootIds.includes(product.productRootId);
                        const isAdding =
                          s.addingUpsellProductId === product.productId ||
                          Boolean(product.variants?.some((v) => v.productId === s.addingUpsellProductId));
                        const selectedVariant = s.selectedUpsellVariants[product.productRootId] ?? "";
                        const chosenVariant = selectedVariant
                          ? product.variants?.find((v) => v.productId === selectedVariant)
                          : undefined;
                        const displayPrice = chosenVariant?.formattedPrice || product.formattedPrice;
                        const showPreviousPrice =
                          Boolean(product.formattedPreviousPrice) &&
                          (!chosenVariant || chosenVariant.price === product.price);
                        const canAdd =
                          product.availableForPurchase &&
                          (!product.hasVariants || Boolean(chosenVariant?.availableForPurchase)) &&
                          !isAdded;

                        return html`
                          <div
                            class="flex items-start gap-3 rounded-lg border border-gray-200 bg-surface p-3"
                            style=${cardStyle || nothing}
                          >
                            ${product.imageUrl
                              ? html`<img src=${product.imageUrl} alt=${product.name} class="w-12 h-12 rounded object-cover flex-shrink-0" />`
                              : nothing}
                            <div class="flex-1 min-w-0">
                              <p class="text-xs font-medium text-gray-900 truncate" style=${nameStyle || nothing}>${product.name}</p>
                              <div class="flex items-baseline gap-1.5 mt-0.5 flex-wrap">
                                <span class="text-xs font-semibold text-gray-800" style=${priceStyle || nothing}>${displayPrice}</span>
                                ${product.priceIncludesTax
                                  ? html`<span class="text-[10px] text-gray-500">${this.engine.t("checkout.incTax", "inc. tax")}</span>`
                                  : nothing}
                                ${showPreviousPrice
                                  ? html`<span class="text-[11px] text-gray-500 line-through">${product.formattedPreviousPrice}</span>`
                                  : nothing}
                              </div>
                              ${product.hasVariants && product.variants && product.variants.length > 0
                                ? html`
                                    <div class="checkout-select mt-2">
                                    <select
                                      aria-label=${this.engine.t("checkout.selectOptionFor", "Select option for {0}", product.name)}
                                      class="checkout-input-compact"
                                      style=${selectStyle || nothing}
                                      .value=${selectedVariant}
                                      @change=${(e: Event) =>
                                        this.engine.selectUpsellVariant(
                                          product.productRootId,
                                          (e.target as HTMLSelectElement).value,
                                        )}
                                    >
                                      <option value="">${this.engine.t("checkout.selectOption", "Select option")}</option>
                                      ${product.variants.map(
                                        (v) => html`
                                          <option value=${v.productId} ?disabled=${!v.availableForPurchase}>
                                            ${v.name} — ${v.formattedPrice}${v.availableForPurchase ? "" : ` (${this.engine.t("checkout.outOfStock", "Out of stock")})`}
                                          </option>
                                        `,
                                      )}
                                    </select>
                                    ${selectChevronIcon}
                                    </div>
                                  `
                                : nothing}
                            </div>
                            <button
                              type="button"
                              ?disabled=${!canAdd || isAdding}
                              @click=${() => void this.engine.addUpsellProduct(product, suggestion.upsellRuleId)}
                              style=${!isAdded && buttonStyle ? buttonStyle : nothing}
                              class="flex-shrink-0 ${isAdded
                                ? "checkout-badge checkout-badge--success px-2.5 py-1.5"
                                : "checkout-button-primary px-3 py-2 text-xs"}"
                            >
                              ${isAdded
                                ? this.engine.t("checkout.added", "Added")
                                : isAdding
                                  ? this.engine.t("checkout.adding", "Adding...")
                                  : this.engine.t("checkout.add", "+ Add")}
                            </button>
                          </div>
                        `;
                      })}
                    </div>
                  `;
                })}
              </div>
            `
          : nothing}
      </div>
    `;
  }
}

declare global {
  interface HTMLElementTagNameMap {
    "merchello-order-summary": MerchelloOrderSummaryElement;
  }
}
