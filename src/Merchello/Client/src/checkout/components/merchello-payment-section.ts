import { html, nothing, type TemplateResult } from "lit";
import { customElement, property } from "lit/decorators.js";
import { unsafeHTML } from "lit/directives/unsafe-html.js";
import type { CheckoutEngine } from "../engine/checkout-engine.js";
import { IntegrationType } from "../engine/payment-host.js";
import type { PaymentMethodDto, StorefrontSavedMethodDto, UpsellSuggestionDto } from "../types/checkout.types.js";
import { formatCurrency, parseOrderTermsTokens } from "../utils/formatting.js";
import { buildUpsellElementStyle, sanitizeIconHtml } from "../utils/security.js";
import { formatCheckoutRecurringCadence } from "../utils/subscription-cadence.js";
import { LightDomElement } from "./light-dom-element.js";
import "./merchello-address-form.js";

@customElement("merchello-payment-section")
export class MerchelloPaymentSectionElement extends LightDomElement {
  @property({ attribute: false })
  public engine!: CheckoutEngine;

  public override updated(): void {
    if (this.engine && this.engine.state.upsells.orderBump.length > 0) {
      this.engine.markUpsellSurfaceVisible("orderBump");
    }
  }

  protected override render(): TemplateResult | typeof nothing {
    if (!this.engine) return nothing;
    const s = this.engine.state;
    const selectedMethod = this.engine.selectedPaymentMethod;
    const hasEmbeddedForm = Boolean(
      selectedMethod &&
        (selectedMethod.integrationType === IntegrationType.HostedFields ||
          selectedMethod.integrationType === IntegrationType.Widget ||
          selectedMethod.integrationType === IntegrationType.DirectForm),
    );
    const isDirectForm = selectedMethod?.integrationType === IntegrationType.DirectForm;
    const isDeferredDirectForm = isDirectForm && !selectedMethod?.requiresInvoiceBeforeSession;
    const needsDetailsPrompt =
      hasEmbeddedForm &&
      !isDeferredDirectForm &&
      !s.paymentSession &&
      !s.isPaymentFormInitializing &&
      !this.engine.canInitializePaymentForm(selectedMethod);
    const hasDirectFormFields = !isDirectForm || (s.paymentSession?.formFields?.length ?? 0) > 0;
    const showVaultCheckboxes = Boolean(
      s.isLoggedIn &&
        s.canSavePaymentMethods &&
        selectedMethod &&
        selectedMethod.supportsVaulting &&
        !s.selectedSavedMethodId,
    );
    const showCreditWarning =
      s.isCreditLimitExceeded && selectedMethod?.methodAlias?.toLowerCase() === "purchaseorder";
    const showContainerCard =
      hasEmbeddedForm &&
      (s.isPaymentFormInitializing ||
        needsDetailsPrompt ||
        showVaultCheckboxes ||
        showCreditWarning ||
        (Boolean(s.paymentSession) && hasDirectFormFields));
    const isSubmitting = s.phase === "submitting" || s.phase === "redirecting";
    const isZeroTotal = this.engine.isZeroTotalOrder;
    const totalLabel =
      s.appliedGiftCards.length > 0
        ? s.formattedRemainingBalanceDue ||
          formatCurrency(
            s.remainingBalanceDue,
            s.basket.displayCurrencySymbol || s.basket.currencySymbol,
            s.currencyDecimalPlaces,
            s.culture,
          )
        : s.basket.formattedDisplayTotal ||
          formatCurrency(
            s.basket.displayTotal,
            s.basket.displayCurrencySymbol || s.basket.currencySymbol,
            s.currencyDecimalPlaces,
            s.culture,
          );

    return html`
      <section class="checkout-section border-b-0 pb-0" aria-labelledby="checkout-payment-heading">
        <div class="mb-3">
          <h2 id="checkout-payment-heading" class="font-heading text-lg font-semibold text-gray-900">
            ${this.engine.t("checkout.payment", "Payment")}
          </h2>
          <p class="text-xs text-gray-500 mt-0.5">
            ${isZeroTotal
              ? this.engine.t("checkout.noPaymentRequired", "No payment is required for this order.")
              : this.engine.t("checkout.transactionsEncrypted", "All transactions are secure and encrypted.")}
          </p>
        </div>

        ${isZeroTotal
          ? html`
              <div
                role="status"
                class="mb-4 rounded-xl border border-green-200 bg-green-50 p-4 flex items-center gap-3 text-sm text-green-900"
              >
                <svg class="w-5 h-5 text-green-600 flex-shrink-0" fill="none" stroke="currentColor" viewBox="0 0 24 24" aria-hidden="true">
                  <path stroke-linecap="round" stroke-linejoin="round" stroke-width="2" d="M9 12l2 2 4-4m6 2a9 9 0 11-18 0 9 9 0 0118 0z"></path>
                </svg>
                <span>
                  ${s.isFullyCoveredByGiftCards
                    ? this.engine.t("checkout.giftCardCoversFullTotalPrefix", "Your gift card covers the full order total. Click")
                    : this.engine.t("checkout.zeroTotalPrefix", "No payment required — your order total is {0}. Click", totalLabel)}
                  <strong>${this.engine.t("checkout.completeOrder", "Complete Order")}</strong>
                  ${this.engine.t("checkout.belowToFinish", "below to finish.")}
                </span>
              </div>
            `
          : s.isPaymentLoading
          ? html`
              <div class="space-y-2.5">
                <div class="h-14 checkout-skeleton rounded-lg"></div>
                <div class="h-32 checkout-skeleton rounded-lg"></div>
              </div>
            `
          : html`
              <!-- Saved Payment Methods (authenticated customers) -->
              ${s.isLoggedIn && s.savedPaymentMethods.length > 0
                ? this._renderSavedMethods(s.savedPaymentMethods)
                : nothing}

              <!-- Standard Storefront Payment Methods -->
              ${s.paymentMethods.length > 0
                ? html`
                    <div class="space-y-2.5 mb-4" role="radiogroup" aria-label=${this.engine.t("checkout.paymentMethods", "Payment methods")}>
                      ${s.paymentMethods.map((method) => this._renderPaymentMethodOption(method))}
                    </div>

                    <!-- Embedded SDK / Hosted Fields / Widget / DirectForm host -->
                    ${hasEmbeddedForm
                      ? html`
                          <div
                            id="payment-form-container"
                            class="${showContainerCard ? "mb-5 rounded-xl border border-gray-200 bg-gray-50/70 p-4" : ""}"
                          >
                            ${needsDetailsPrompt
                              ? html`
                                  <div class="rounded-lg border border-gray-200 bg-white p-3 text-xs text-gray-600">
                                    ${this.engine.t(
                                      "checkout.completeDetailsForPayment",
                                      "Complete your contact email and delivery address above to load the secure payment form.",
                                    )}
                                  </div>
                                `
                              : nothing}

                            ${s.isPaymentFormInitializing
                              ? html`
                                  <div class="space-y-2.5 mb-2" role="status" aria-label=${this.engine.t("checkout.loadingPaymentForm", "Loading payment form")}>
                                    <div class="h-10 checkout-skeleton rounded-lg"></div>
                                    <div class="grid grid-cols-2 gap-2.5">
                                      <div class="h-10 checkout-skeleton rounded-lg"></div>
                                      <div class="h-10 checkout-skeleton rounded-lg"></div>
                                    </div>
                                  </div>
                                `
                              : nothing}

                            <!-- Keep SDK hosts measurable in layout during init (never display:none) -->
                            <div
                              id="hosted-fields-container"
                              class="${s.isPaymentFormInitializing ? "checkout-sdk-host--initializing" : ""}"
                            ></div>
                            <div
                              id="widget-container"
                              class="${s.isPaymentFormInitializing ? "checkout-sdk-host--initializing" : ""}"
                            ></div>
                            <div
                              id="direct-form-container"
                              class="${s.isPaymentFormInitializing ? "checkout-sdk-host--initializing" : ""}"
                            ></div>

                            ${showCreditWarning
                              ? html`
                                  <div role="alert" class="mt-3 rounded-lg border border-amber-300 bg-amber-50 p-3 text-xs text-amber-900">
                                    ${this.engine.t(
                                      "checkout.creditLimitWarning",
                                      "You are currently over your account credit limit. Your order may require manual approval.",
                                    )}
                                  </div>
                                `
                              : nothing}

                            ${showVaultCheckboxes
                              ? html`
                                  <div class="mt-4 pt-3 border-t border-gray-200 space-y-2">
                                    <label class="inline-flex items-center gap-2.5 cursor-pointer select-none">
                                      <input
                                        type="checkbox"
                                        .checked=${s.savePaymentMethod}
                                        @change=${(e: Event) =>
                                          this.engine.setSavePaymentMethod((e.target as HTMLInputElement).checked)}
                                        class="w-4 h-4 rounded border-gray-300 text-accent focus:ring-accent"
                                      />
                                      <span class="text-sm text-gray-700">
                                        ${this.engine.t("checkout.savePaymentMethod", "Save payment method for future purchases")}
                                      </span>
                                    </label>

                                    ${s.savePaymentMethod
                                      ? html`
                                          <label class="flex items-center gap-2.5 ps-6 cursor-pointer select-none">
                                            <input
                                              type="checkbox"
                                              .checked=${s.setAsDefaultMethod}
                                              @change=${(e: Event) =>
                                                this.engine.setSetAsDefaultMethod((e.target as HTMLInputElement).checked)}
                                              class="w-4 h-4 rounded border-gray-300 text-accent focus:ring-accent"
                                            />
                                            <span class="text-xs text-gray-600">
                                              ${this.engine.t("checkout.setAsDefaultPaymentMethod", "Set as my default payment method")}
                                            </span>
                                          </label>
                                        `
                                      : nothing}
                                  </div>
                                `
                              : nothing}
                          </div>
                        `
                      : nothing}
                  `
                : s.savedPaymentMethods.length === 0 && !s.paymentError
                  ? html`
                      <div class="rounded-lg border border-gray-200 bg-gray-50 p-4 text-sm text-gray-600 mb-4">
                        ${this.engine.hasSubscriptionItems
                          ? this.engine.t(
                              "checkout.noSubscriptionPaymentMethodsAvailable",
                              "No subscription-capable payment methods are currently available for your cart. Please contact support.",
                            )
                          : this.engine.t(
                              "checkout.noPaymentMethodsAvailable",
                              "No payment methods are currently available. Please contact support.",
                            )}
                      </div>
                    `
                  : nothing}
            `}

        ${s.paymentError
          ? html`
              <div role="alert" class="mb-4 rounded-lg border border-red-200 bg-red-50 p-3.5 text-sm text-red-700">
                ${s.paymentError}
              </div>
            `
          : nothing}

        <!-- Billing Address Sub-Section (Shopify-style inside Payment) -->
        ${this._renderBillingAddressSubSection()}

        <!-- Order Bump Upsells -->
        ${s.upsells.orderBump.length > 0 ? this._renderOrderBumps(s.upsells.orderBump) : nothing}

        <!-- Order Terms & Conditions -->
        ${s.orderTerms.showCheckbox ? this._renderOrderTerms() : nothing}

        <!-- Recurring Subscription Billing Disclosure & Mandatory Consent (P5.1) -->
        ${this.engine.hasSubscriptionItems
          ? html`
              <div
                class="mt-4 rounded-xl border border-indigo-200 bg-indigo-50/70 p-4 text-sm text-gray-800"
                data-testid="subscription-recurring-consent"
              >
                <p class="font-semibold text-gray-900 mb-1">
                  ${this.engine.t("checkout.recurringSubscriptionSummary", "Recurring Subscription Summary")}
                </p>
                <ul class="list-disc ps-5 text-xs text-gray-700 space-y-1 mb-3">
                  ${this.engine.subscriptionLineItems.map(
                    (li) => {
                      const cadence = formatCheckoutRecurringCadence(
                        li.subscriptionBillingInterval,
                        li.subscriptionBillingIntervalCount,
                        (k, fb, ...args) => this.engine.t(k, fb, ...args),
                      );
                      return html`
                        <li>
                          <strong>${li.productRootName || li.name}</strong> —
                          ${li.formattedDisplayLineTotal || li.formattedLineTotal}
                          (${cadence}${(li.subscriptionTrialDays ?? 0) > 0
                            ? ` · ${this.engine.t("checkout.freeTrialDays", "{0}-day free trial", li.subscriptionTrialDays!)}`
                            : ""})
                        </li>
                      `;
                    },
                  )}
                </ul>
                <label class="flex items-start gap-2.5 cursor-pointer">
                  <input
                    type="checkbox"
                    .checked=${s.acceptedRecurringBilling}
                    aria-invalid=${s.errors.acceptedRecurringBilling ? "true" : "false"}
                    aria-describedby=${s.errors.acceptedRecurringBilling ? "recurring-billing-error" : nothing}
                    @change=${(e: Event) =>
                      this.engine.setAcceptedRecurringBilling((e.target as HTMLInputElement).checked)}
                    class="mt-0.5 w-4 h-4 rounded border-gray-300 text-accent focus:ring-accent"
                  />
                  <span class="text-xs text-gray-700">
                    ${this.engine.t(
                      "checkout.recurringBillingConsent",
                      "I authorize recurring charges according to the subscription schedule shown above until I cancel in my account portal.",
                    )}
                  </span>
                </label>
                ${s.errors.acceptedRecurringBilling
                  ? html`<p id="recurring-billing-error" role="alert" class="mt-2 text-xs text-red-600">${s.errors.acceptedRecurringBilling}</p>`
                  : nothing}
              </div>
            `
          : nothing}

        <!-- Desktop Pay Now Button (hidden when Widget adapter owns the CTA like PayPal) -->
        ${!this.engine.isWidgetOwnedSubmit
          ? html`
              <div class="mt-6 hidden lg:block">
                <button
                  type="submit"
                  class="w-full checkout-button-primary py-3.5 text-base font-semibold shadow-sm"
                  ?disabled=${this.engine.isBusy}
                  aria-busy=${isSubmitting ? "true" : "false"}
                >
                  ${isSubmitting
                    ? html`
                        <span class="inline-flex items-center justify-center gap-2">
                          <svg class="animate-spin h-5 w-5" viewBox="0 0 24 24">
                            <circle class="opacity-25" cx="12" cy="12" r="10" stroke="currentColor" stroke-width="4" fill="none"></circle>
                            <path class="opacity-75" fill="currentColor" d="M4 12a8 8 0 018-8V0C5.373 0 0 5.373 0 12h4z"></path>
                          </svg>
                          <span>${this.engine.t("checkout.processingPayment", "Processing payment...")}</span>
                        </span>
                      `
                    : isZeroTotal
                      ? html`<span>${this.engine.t("checkout.completeOrder", "Complete Order")}</span>`
                      : html`<span>${this.engine.formatPayButtonLabel(totalLabel)}</span>`}
                </button>
              </div>
            `
          : nothing}
      </section>
    `;
  }

  private _renderSavedMethods(methods: StorefrontSavedMethodDto[]): TemplateResult {
    const s = this.engine.state;
    return html`
      <div class="mb-4">
        <p class="text-xs font-semibold uppercase tracking-wider text-gray-500 mb-2">
          ${this.engine.t("checkout.savedPaymentMethods", "Saved payment methods")}
        </p>
        <div class="space-y-2">
          ${methods.map((saved) => {
            const isSelected = s.selectedSavedMethodId === saved.id;
            const safeIcon = saved.iconHtml ? sanitizeIconHtml(saved.iconHtml) : "";
            return html`
              <label
                class="flex items-center gap-3 p-3.5 rounded-xl border transition-all ${saved.isExpired
                  ? "opacity-55 cursor-not-allowed border-gray-200 bg-gray-50"
                  : isSelected
                    ? "cursor-pointer border-accent bg-accent/5 ring-1 ring-accent"
                    : "cursor-pointer border-gray-200 bg-white hover:border-gray-300"}"
              >
                <input
                  type="radio"
                  name="checkout-payment-choice"
                  .value=${`saved:${saved.id}`}
                  .checked=${isSelected}
                  ?disabled=${saved.isExpired}
                  @change=${() => void this.engine.selectSavedPaymentMethod(saved.id)}
                  class="w-4 h-4 text-accent focus:ring-accent"
                />
                ${safeIcon ? html`<span class="flex-shrink-0">${unsafeHTML(safeIcon)}</span>` : nothing}
                <div class="flex-1 min-w-0">
                  <div class="flex flex-wrap items-center gap-1.5">
                    <span class="text-sm font-medium text-gray-900">${saved.displayLabel}</span>
                    ${saved.isDefault
                      ? html`<span class="rounded-full bg-gray-100 px-2 py-0.5 text-[11px] font-medium text-gray-700">${this.engine.t("checkout.default", "Default")}</span>`
                      : nothing}
                    ${saved.isExpired
                      ? html`<span class="rounded-full bg-red-100 px-2 py-0.5 text-[11px] font-medium text-red-700">${this.engine.t("checkout.expired", "Expired")}</span>`
                      : nothing}
                  </div>
                  ${saved.expiryFormatted
                    ? html`<p class="text-xs text-gray-500">${this.engine.t("checkout.expiresOn", "Expires {0}", saved.expiryFormatted)}</p>`
                    : nothing}
                </div>
              </label>
            `;
          })}
        </div>
        ${s.paymentMethods.length > 0
          ? html`<p class="text-xs font-semibold uppercase tracking-wider text-gray-500 mt-4 mb-2">${this.engine.t("checkout.orPayWith", "Or pay with")}</p>`
          : nothing}
      </div>
    `;
  }

  private _renderPaymentMethodOption(method: PaymentMethodDto): TemplateResult {
    const s = this.engine.state;
    const key = `${method.providerAlias}:${method.methodAlias || ""}`;
    const isSelected = !s.selectedSavedMethodId && s.selectedPaymentMethodKey === key;
    const iconHtml = this.engine.paymentHost.getMethodIcon(method);
    const customStyle = this.engine.paymentHost.getMethodStyle(method, isSelected);
    const hasCustomTextColor = Boolean(
      isSelected ? method.checkoutStyle?.selectedTextColor || method.checkoutStyle?.textColor : method.checkoutStyle?.textColor,
    );

    return html`
      <label
        style=${customStyle || nothing}
        class="flex items-center gap-3 p-3.5 rounded-xl border cursor-pointer transition-all ${isSelected
          ? "border-accent bg-accent/5 ring-1 ring-accent"
          : "border-gray-200 bg-white hover:border-gray-300"}"
      >
        <input
          type="radio"
          name="checkout-payment-choice"
          .value=${key}
          .checked=${isSelected}
          @change=${() => void this.engine.selectPaymentMethod(method)}
          class="w-4 h-4 text-accent focus:ring-accent"
        />
        <div class="flex items-center gap-2.5 flex-1 min-w-0">
          ${iconHtml ? html`<span class="flex-shrink-0">${unsafeHTML(iconHtml)}</span>` : nothing}
          <div class="min-w-0 flex-1">
            <div class="flex items-center justify-between gap-2">
              <span class="text-sm font-medium ${hasCustomTextColor ? "" : "text-gray-900"} block">${method.displayName}</span>
              ${method.formattedFeeLabel
                ? html`<span class="rounded-full bg-gray-100 px-2 py-0.5 text-[11px] font-medium text-gray-700 flex-shrink-0">${method.formattedFeeLabel}</span>`
                : nothing}
            </div>
            ${method.description
              ? html`<span class="text-xs ${hasCustomTextColor ? "opacity-80" : "text-gray-500"} block mt-0.5">${method.description}</span>`
              : nothing}
          </div>
        </div>
      </label>
    `;
  }

  private _renderBillingSavedAddressPicker(): TemplateResult | typeof nothing {
    const s = this.engine.state;
    if (!s.isLoggedIn || s.savedAddresses.length === 0) {
      return nothing;
    }

    return html`
      <div class="mb-3">
        <label for="checkout-saved-billing-address" class="block text-xs font-medium text-gray-600 mb-1">
          ${this.engine.t("checkout.useSavedBillingAddress", "Use a saved billing address")}
        </label>
        <select
          id="checkout-saved-billing-address"
          class="checkout-input-compact bg-white w-full"
          @change=${(e: Event) => {
            const selectEl = e.target as HTMLSelectElement;
            const val = selectEl.value;
            if (val) {
              void this.engine.applySavedAddress("billing", val);
              selectEl.value = "";
            }
          }}
        >
          <option value="">${this.engine.t("checkout.selectSavedAddress", "Select a saved address...")}</option>
          ${s.savedAddresses.map(
            (addr) => html`
              <option value=${addr.id}>
                ${addr.label || addr.name || addr.addressOne || this.engine.t("checkout.savedAddress", "Saved address")} — ${[addr.addressOne, addr.townCity, addr.postalCode].filter(Boolean).join(", ")}
              </option>
            `,
          )}
        </select>
      </div>
    `;
  }

  private _renderBillingAddressSubSection(): TemplateResult {
    const s = this.engine.state;

    if (!s.requiresShipping) {
      return html`
        <div class="mt-6 pt-5 border-t border-gray-200">
          <h3 class="text-sm font-semibold text-gray-900 mb-3">
            ${this.engine.t("checkout.billingAddress", "Billing address")}
          </h3>
          ${this._renderBillingSavedAddressPicker()}
          <merchello-address-form
            .engine=${this.engine}
            addressType="billing"
            ?requirePhone=${s.isBillingPhoneRequired}
          ></merchello-address-form>
        </div>
      `;
    }

    return html`
      <div class="mt-6 pt-5 border-t border-gray-200">
        <h3 class="text-sm font-semibold text-gray-900 mb-2.5">
          ${this.engine.t("checkout.billingAddress", "Billing address")}
        </h3>
        <label class="inline-flex items-center gap-2.5 cursor-pointer select-none">
          <input
            type="checkbox"
            .checked=${s.billingSameAsShipping}
            @change=${(e: Event) => this.engine.setBillingSameAsShipping((e.target as HTMLInputElement).checked)}
            class="w-4 h-4 rounded border-gray-300 text-accent focus:ring-accent"
          />
          <span class="text-sm text-gray-700">${this.engine.t("checkout.useShippingAsBilling", "Use shipping address as billing address")}</span>
        </label>

        ${!s.billingSameAsShipping
          ? html`
              <div class="mt-4 rounded-xl border border-gray-200 bg-gray-50/70 p-4 checkout-animate-fade-in">
                ${this._renderBillingSavedAddressPicker()}
                <merchello-address-form
                  .engine=${this.engine}
                  addressType="billing"
                  ?requirePhone=${s.isBillingPhoneRequired}
                ></merchello-address-form>
              </div>
            `
          : nothing}
      </div>
    `;
  }

  private _renderOrderBumps(bumps: UpsellSuggestionDto[]): TemplateResult {
    const s = this.engine.state;
    return html`
      <div class="mt-6 space-y-3" aria-label=${this.engine.t("checkout.recommendedAddOns", "Recommended add-ons")}>
        ${bumps.map((bump) => {
          const surface = bump.displayStyles?.orderBump ?? bump.displayStyles?.checkoutInline;
          const containerStyle = buildUpsellElementStyle(surface?.container);
          const headingStyle = buildUpsellElementStyle(surface?.heading);
          const messageStyle = buildUpsellElementStyle(surface?.message);
          const cardStyle = buildUpsellElementStyle(surface?.productCard);
          const nameStyle = buildUpsellElementStyle(surface?.productName);
          const priceStyle = buildUpsellElementStyle(surface?.productPrice);
          const selectStyle = buildUpsellElementStyle(surface?.variantSelector);

          return html`
            <div
              class="rounded-xl border-2 border-dashed border-accent/40 bg-accent/5 p-4 space-y-3"
              style=${containerStyle || nothing}
            >
              <div>
                <p class="text-sm font-semibold text-gray-900" style=${headingStyle || nothing}>
                  ${bump.heading || this.engine.t("checkout.addToYourOrder", "Add to your order")}
                </p>
                ${bump.message
                  ? html`<p class="text-xs text-gray-600 mt-0.5" style=${messageStyle || nothing}>${bump.message}</p>`
                  : nothing}
              </div>

              <div class="space-y-2.5">
                ${bump.products.map((product) => {
                  const matchingLine = this.engine.findMatchingBasketLineItem(product);
                  const isChecked =
                    Boolean(matchingLine) || s.addedUpsellRootIds.includes(product.productRootId);
                  const isBusy =
                    s.addingUpsellProductId === product.productId ||
                    (Boolean(matchingLine) && s.removingLineItemId === matchingLine!.id);
                  const selectedVariant = s.selectedUpsellVariants[product.productRootId] ?? "";
                  const chosenVariant = selectedVariant
                    ? product.variants?.find((v) => v.productId === selectedVariant)
                    : undefined;
                  const displayPrice = chosenVariant?.formattedPrice || product.formattedPrice;
                  const showPreviousPrice =
                    Boolean(product.formattedPreviousPrice) &&
                    (!chosenVariant || chosenVariant.price === product.price);
                  const canToggleOn =
                    product.availableForPurchase &&
                    (!product.hasVariants || Boolean(chosenVariant?.availableForPurchase));
                  const checkboxDisabled = isBusy || (!isChecked && !canToggleOn);

                  return html`
                    <div
                      class="flex items-start gap-3 rounded-lg bg-white border border-gray-200 p-3"
                      style=${cardStyle || nothing}
                    >
                      <input
                        type="checkbox"
                        class="mt-1 w-4 h-4 rounded border-gray-300 text-accent focus:ring-accent flex-shrink-0 cursor-pointer disabled:cursor-not-allowed"
                        aria-label=${isChecked
                          ? this.engine.t("checkout.removeItemAria", "Remove {0}", product.name)
                          : this.engine.t("checkout.addItemAria", "Add {0}", product.name)}
                        .checked=${isChecked}
                        ?disabled=${checkboxDisabled}
                        @change=${(e: Event) =>
                          void this.engine.toggleOrderBump(
                            product,
                            bump.upsellRuleId,
                            (e.target as HTMLInputElement).checked,
                          )}
                      />
                      ${product.imageUrl
                        ? html`
                            <img
                              src=${product.imageUrl}
                              alt=${product.name}
                              class="w-12 h-12 rounded-md object-cover border border-gray-100 flex-shrink-0"
                            />
                          `
                        : nothing}
                      <div class="flex-1 min-w-0">
                        <div class="flex flex-wrap items-center gap-2">
                          <p class="text-sm font-medium text-gray-900" style=${nameStyle || nothing}>${product.name}</p>
                          ${isBusy
                            ? html`<span class="text-xs text-gray-500">${isChecked ? this.engine.t("checkout.removing", "Removing...") : this.engine.t("checkout.adding", "Adding...")}</span>`
                            : isChecked
                              ? html`<span class="rounded-full bg-green-100 px-2 py-0.5 text-[11px] font-medium text-green-800">${this.engine.t("checkout.added", "Added")}</span>`
                              : nothing}
                        </div>
                        <div class="flex items-baseline gap-2 mt-0.5">
                          <span class="text-sm font-semibold text-gray-900" style=${priceStyle || nothing}>${displayPrice}</span>
                          ${showPreviousPrice
                            ? html`<span class="text-xs text-gray-400 line-through">${product.formattedPreviousPrice}</span>`
                            : nothing}
                        </div>
                        ${product.hasVariants && product.variants && product.variants.length > 0
                          ? html`
                              <select
                                aria-label=${this.engine.t("checkout.selectOptionFor", "Select option for {0}", product.name)}
                                class="checkout-input-compact mt-2 text-xs py-1.5"
                                style=${selectStyle || nothing}
                                ?disabled=${isChecked || isBusy}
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
                            `
                          : nothing}
                      </div>
                    </div>
                  `;
                })}
              </div>
            </div>
          `;
        })}
      </div>
    `;
  }

  private _renderOrderTerms(): TemplateResult {
    const s = this.engine.state;
    const segments = parseOrderTermsTokens(s.orderTerms.checkboxText, (k, fb, ...a) => this.engine.t(k, fb, ...a));
    const termsError = s.errors.acceptedTerms;

    return html`
      <div class="mt-5">
        <label class="inline-flex items-start gap-2.5 cursor-pointer">
          <input
            type="checkbox"
            .checked=${s.acceptedTerms}
            @change=${(e: Event) => this.engine.setAcceptedTerms((e.target as HTMLInputElement).checked)}
            aria-invalid=${termsError ? "true" : "false"}
            aria-describedby=${termsError ? "checkout-terms-error" : nothing}
            class="w-4 h-4 mt-0.5 rounded border-gray-300 text-accent focus:ring-accent ${termsError ? "border-red-500" : ""}"
          />
          <span class="text-sm text-gray-700 leading-snug">
            ${segments.map((seg) =>
              seg.isLink && seg.key
                ? html`
                    <button
                      type="button"
                      @click=${(e: Event) => {
                        e.preventDefault();
                        e.stopPropagation();
                        void this.engine.openTermsModal(seg.key!);
                      }}
                      class="text-accent underline hover:no-underline font-medium"
                    >
                      ${seg.text}
                    </button>
                  `
                : seg.text,
            )}
            ${s.orderTerms.checkboxRequired
              ? html`<span class="text-red-500 ms-0.5" aria-hidden="true">*</span>`
              : nothing}
          </span>
        </label>
        ${termsError ? html`<p id="checkout-terms-error" role="alert" class="checkout-error text-xs mt-1">${termsError}</p>` : nothing}
      </div>
    `;
  }
}

declare global {
  interface HTMLElementTagNameMap {
    "merchello-payment-section": MerchelloPaymentSectionElement;
  }
}
