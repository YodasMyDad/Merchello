import { html, nothing, type TemplateResult } from "lit";
import { customElement, property } from "lit/decorators.js";
import { unsafeHTML } from "lit/directives/unsafe-html.js";
import type { CheckoutEngine } from "../engine/checkout-engine.js";
import { IntegrationType } from "../engine/payment-host.js";
import type { PaymentMethodDto, StorefrontSavedMethodDto, UpsellSuggestionDto } from "../types/checkout.types.js";
import { formatCurrency, parseOrderTermsTokens } from "../utils/formatting.js";
import { buildUpsellElementStyle, sanitizeIconHtml } from "../utils/security.js";
import { formatCheckoutRecurringCadence } from "../utils/subscription-cadence.js";
import { describeCheckoutRenewal } from "../utils/subscription-renewal.js";
import { noticeIcons, renderFieldError, selectChevronIcon, spinnerIcon } from "./form-fields.js";
import { renderStopWaitingNotice } from "./stop-waiting-notice.js";
import { LightDomElement } from "./light-dom-element.js";

@customElement("merchello-payment-section")
export class MerchelloPaymentSectionElement extends LightDomElement {
  @property({ attribute: false })
  public engine!: CheckoutEngine;

  private _hadAccountContinueFocus = false;

  public override willUpdate(): void {
    const active = document.activeElement;
    this._hadAccountContinueFocus =
      active instanceof HTMLElement && this.contains(active) && active.hasAttribute("data-payment-account-continue");
  }

  public override updated(): void {
    if (this.engine && this.engine.state.upsells.orderBump.length > 0) {
      this.engine.markUpsellSurfaceVisible("orderBump");
    }
    // "Create account and continue" is replaced by the card form once the account exists. Keep keyboard focus
    // in the payment section (on the chosen method, just above the new fields) instead of dropping it to <body>.
    if (this._hadAccountContinueFocus && !this.querySelector("[data-payment-account-continue]")) {
      this._hadAccountContinueFocus = false;
      const target =
        this.querySelector<HTMLElement>('.checkout-choice--selected input[type="radio"]') ??
        this.querySelector<HTMLElement>("#checkout-payment-heading");
      if (target) {
        if (target.tabIndex < 0 && !target.hasAttribute("tabindex")) {
          target.setAttribute("tabindex", "-1");
        }
        target.focus({ preventScroll: true });
      }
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
      !this.engine.canInitializePaymentForm(selectedMethod) &&
      !(this.engine.isWaitingForBuyer && this.engine.hasDetailsForPaymentForm(selectedMethod));
    // Account-required order with nobody signed in: the form cannot load yet, and the fix is one explicit step.
    const needsAccountPrompt = needsDetailsPrompt && this.engine.isPaymentFormWaitingForAccount;
    const hasDirectFormFields = !isDirectForm || (s.paymentSession?.formFields?.length ?? 0) > 0;
    const isEffectiveLoggedIn = s.isLoggedIn && !this.engine.isGuestOnlyMode;
    const hasSubscriptions = this.engine.hasSubscriptionItems;
    const canVaultSelectedMethod = Boolean(
      isEffectiveLoggedIn &&
        s.canSavePaymentMethods &&
        selectedMethod &&
        selectedMethod.supportsVaulting &&
        !s.selectedSavedMethodId &&
        !hasSubscriptions,
    );
    const showCreditWarning =
      s.isCreditLimitExceeded && selectedMethod?.methodAlias?.toLowerCase() === "purchaseorder";
    // A provider form can stay mounted while its session is being refreshed (shipping / discount change
    // invalidates the session ~300ms before re-init). Keep the panel around whatever is mounted.
    const hasMountedProviderForm = ["hosted-fields-container", "widget-container", "direct-form-container"].some(
      (id) => (this.querySelector(`#${id}`)?.childElementCount ?? 0) > 0,
    );
    // "Save this card" only makes sense beside a card form: never under a form that failed to load.
    const showVaultCheckboxes = canVaultSelectedMethod && (hasMountedProviderForm || Boolean(s.paymentSession));
    // The provider form could not be loaded: offer a way to retry without making the shopper reselect.
    const canRetryPaymentForm =
      hasEmbeddedForm &&
      Boolean(s.paymentError) &&
      !s.paymentSession &&
      !s.isPaymentFormInitializing &&
      !hasMountedProviderForm &&
      this.engine.canInitializePaymentForm(selectedMethod);
    const showPanel =
      hasEmbeddedForm &&
      (hasMountedProviderForm ||
        s.isPaymentFormInitializing ||
        needsDetailsPrompt ||
        showVaultCheckboxes ||
        showCreditWarning ||
        (Boolean(s.paymentSession) && hasDirectFormFields));
    const isSubmitting = s.phase === "submitting" || s.phase === "redirecting";
    const isZeroTotal = this.engine.isZeroTotalOrder;
    // Only the warning and its button, so paying again takes a choice of its own
    const isGivenUp = this.engine.isPaymentGivenUp;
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
    const scopedError = this.engine.generalErrorScope === "payment" ? s.generalError : "";
    // Both can be present (e.g. methods failed to load AND the shopper pressed Pay): show each once.
    const paymentMessages = [...new Set([s.paymentError, scopedError].filter((m): m is string => Boolean(m)))];

    // One list for saved + standard methods. Rows keep a stable DOM position; CSS `order` places the
    // payment form panel directly beneath the selected method without ever moving the SDK host nodes.
    const savedMethods = isEffectiveLoggedIn ? s.savedPaymentMethods : [];
    const rowCount = savedMethods.length + s.paymentMethods.length;
    const selectedMethodIndex = selectedMethod
      ? s.paymentMethods.findIndex(
          (m) => `${m.providerAlias}:${m.methodAlias || ""}` === s.selectedPaymentMethodKey,
        )
      : -1;
    const selectedRowIndex = selectedMethodIndex >= 0 ? savedMethods.length + selectedMethodIndex : -1;
    const isPanelLast = showPanel && selectedRowIndex === rowCount - 1;
    // A lone method is stated rather than offered: no radio, nothing that looks (de)selectable.
    const isSingleChoice = rowCount === 1;

    return html`
      <section class="checkout-section" aria-labelledby="checkout-payment-heading">
        <div class="mb-3.5">
          <h2 id="checkout-payment-heading" class="checkout-section-title">
            ${this.engine.t("checkout.payment", "Payment")}
          </h2>
          <p class="checkout-section-hint flex items-center gap-1.5">
            ${isZeroTotal
              ? nothing
              : html`
                  <svg class="w-4 h-4 flex-shrink-0" fill="none" stroke="currentColor" viewBox="0 0 24 24" aria-hidden="true">
                    <path stroke-linecap="round" stroke-linejoin="round" stroke-width="2" d="M12 15v2m-6 4h12a2 2 0 002-2v-6a2 2 0 00-2-2H6a2 2 0 00-2 2v6a2 2 0 002 2zm10-10V7a4 4 0 00-8 0v4h8z"></path>
                  </svg>
                `}
            <span>
              ${isZeroTotal
                ? this.engine.t("checkout.noPaymentRequired", "No payment is required for this order.")
                : this.engine.t("checkout.transactionsEncrypted", "All transactions are secure and encrypted.")}
            </span>
          </p>
        </div>

        ${paymentMessages.length > 0
          ? html`
              <div role="alert" tabindex="-1" data-checkout-error-anchor class="checkout-notice checkout-notice--error mb-3">
                ${noticeIcons.error}
                <div class="space-y-1">
                  ${paymentMessages.map((message) => html`<p class="font-medium">${message}</p>`)}
                  ${canRetryPaymentForm
                    ? html`
                        <button
                          type="button"
                          class="checkout-link text-sm"
                          data-payment-retry
                          @click=${() => void this._retryPaymentForm()}
                        >
                          ${this.engine.t("checkout.tryAgain", "Try again")}
                        </button>
                      `
                    : nothing}
                </div>
              </div>
            `
          : nothing}

        ${isSubmitting ? renderStopWaitingNotice(this.engine) : nothing}

        ${this.engine.canPayAnotherWay && !isZeroTotal
          ? html`
              <div role="status" data-pay-another-way class="checkout-notice checkout-notice--neutral mb-3">
                ${noticeIcons.info}
                <div class="space-y-1">
                  <p>${this.engine.payAnotherWayWarning}</p>
                  <button
                    type="button"
                    class="checkout-link text-sm"
                    ?disabled=${this.engine.isBusy}
                    @click=${() => void this._payAnotherWay()}
                  >
                    ${this.engine.t("checkout.payAnotherWay", "Pay another way")}
                  </button>
                </div>
              </div>
            `
          : nothing}

        ${this.engine.paymentFormNotice && hasEmbeddedForm && !isZeroTotal
          ? html`
              <div role="status" data-payment-form-notice class="checkout-notice checkout-notice--neutral mb-3">
                ${noticeIcons.info}
                <p>${this.engine.paymentFormNotice}</p>
              </div>
            `
          : nothing}

        ${s.basket.formattedChangedQuoteTax
          ? html`
              <div role="status" data-quote-tax-notice class="checkout-notice checkout-notice--info mb-3">
                ${noticeIcons.info}
                <p>
                  ${this.engine.t(
                    "checkout.quoteTaxChanged",
                    "Your order goes to a different country or region than this quote was made for, so its tax is now {0}. Only the tax has changed.",
                    s.basket.formattedChangedQuoteTax,
                  )}
                </p>
              </div>
            `
          : nothing}

        ${isZeroTotal
          ? html`
              <div role="status" class="checkout-notice checkout-notice--success">
                ${noticeIcons.success}
                <span>
                  ${s.isFullyCoveredByGiftCards
                    ? s.appliedGiftCards.length > 0 &&
                      s.appliedGiftCards.every((g) => Boolean(g.isStoreCredit || g.cardType === "StoreCredit"))
                      ? this.engine.t("checkout.storeCreditCoversFullTotalPrefix", "Your store credit covers the full order total. Click")
                      : this.engine.t("checkout.giftCardCoversFullTotalPrefix", "Your gift card covers the full order total. Click")
                    : this.engine.t("checkout.zeroTotalPrefix", "No payment required — your order total is {0}. Click", totalLabel)}
                  <strong>${this.engine.t("checkout.completeOrder", "Complete Order")}</strong>
                  ${this.engine.t("checkout.belowToFinish", "below to finish.")}
                </span>
              </div>
            `
          : isGivenUp
            ? nothing
            : s.isPaymentLoading
            ? html`
                <div class="space-y-px" role="status" aria-label=${this.engine.t("checkout.loadingPaymentForm", "Loading payment form")}>
                  <div class="h-14 checkout-skeleton rounded-t-xl rounded-b-none"></div>
                  <div class="h-28 checkout-skeleton rounded-b-xl rounded-t-none"></div>
                </div>
              `
            : rowCount > 0
              ? html`
                  <div
                    class="checkout-choice-group checkout-choice-group--ordered"
                    role=${isSingleChoice ? "group" : "radiogroup"}
                    aria-label=${this.engine.t("checkout.paymentMethods", "Payment methods")}
                  >
                    ${savedMethods.map((saved, index) =>
                      this._renderSavedMethodRow(saved, index, index === 0, index === rowCount - 1, isSingleChoice),
                    )}
                    ${s.paymentMethods.map((method, index) => {
                      const rowIndex = savedMethods.length + index;
                      return this._renderPaymentMethodRow(
                        method,
                        rowIndex,
                        rowIndex === 0,
                        rowIndex === rowCount - 1 && !isPanelLast,
                        isSingleChoice,
                      );
                    })}

                    <!-- Embedded SDK / Hosted Fields / Widget / DirectForm host (panel under the selected method) -->
                    ${hasEmbeddedForm
                      ? html`
                          <div
                            id="payment-form-container"
                            style="order: ${selectedRowIndex * 2 + 1}"
                            class="${showPanel ? "checkout-choice-panel" : "checkout-choice-panel-idle"} ${isPanelLast ? "checkout-choice--last" : ""}"
                          >
                            ${needsAccountPrompt
                              ? html`
                                  <div class="flex flex-wrap items-center justify-between gap-x-4 gap-y-3">
                                    <p class="flex flex-1 min-w-[14rem] items-start gap-2.5 text-sm text-gray-600">
                                      <span class="w-5 h-5 flex-shrink-0 text-gray-500 [&>svg]:w-5 [&>svg]:h-5">${noticeIcons.info}</span>
                                      <span>
                                        ${this.engine.t(
                                          "checkout.accountRequiredForPaymentForm",
                                          "This order needs an account. Create yours to enter your payment details.",
                                        )}
                                      </span>
                                    </p>
                                    <!-- A submit button: the form's submit handler runs the same step and moves
                                         focus to the first field that still needs fixing. -->
                                    <button
                                      type="submit"
                                      class="checkout-button-secondary flex-shrink-0"
                                      data-payment-account-continue
                                    >
                                      ${this.engine.t("checkout.createAccountAndContinue", "Create account and continue")}
                                    </button>
                                  </div>
                                `
                              : needsDetailsPrompt
                              ? html`
                                  <p class="flex items-start gap-2.5 text-sm text-gray-600">
                                    <span class="w-5 h-5 flex-shrink-0 text-gray-500 [&>svg]:w-5 [&>svg]:h-5">${noticeIcons.info}</span>
                                    <span data-payment-details-prompt>${this._describeWhatPaymentNeeds()}</span>
                                  </p>
                                `
                              : nothing}

                            <!-- Asked before the card fields. Stripe's Payment Element applies a change to the
                                 session already on screen (typed card kept); providers that cannot do that get a
                                 new session, which reloads the form below, so the choice is best made first. -->
                            ${hasSubscriptions && isEffectiveLoggedIn && selectedMethod?.supportsVaulting && !s.selectedSavedMethodId && (hasMountedProviderForm || Boolean(s.paymentSession))
                              ? html`
                                  <p class="mb-4 pb-3 border-b border-gray-200 text-xs text-gray-600">
                                    ${this.engine.t(
                                      "checkout.subscriptionAutoVaultNotice",
                                      "Your payment method will be saved securely for recurring subscription billing.",
                                    )}
                                  </p>
                                `
                              : nothing}

                            ${showVaultCheckboxes
                              ? html`
                                  <div class="mb-4 pb-4 border-b border-gray-200 space-y-3" data-payment-vault-options>
                                    <label class="checkout-check">
                                      <input
                                        type="checkbox"
                                        autocomplete="off"
                                        .checked=${s.savePaymentMethod}
                                        @change=${(e: Event) =>
                                          this.engine.setSavePaymentMethod((e.target as HTMLInputElement).checked)}
                                      />
                                      <span>
                                        ${this.engine.t("checkout.savePaymentMethod", "Save payment method for future purchases")}
                                      </span>
                                    </label>

                                    ${s.savePaymentMethod
                                      ? html`
                                          <label class="checkout-check">
                                            <input
                                              type="checkbox"
                                              autocomplete="off"
                                              .checked=${s.setAsDefaultMethod}
                                              @change=${(e: Event) =>
                                                this.engine.setSetAsDefaultMethod((e.target as HTMLInputElement).checked)}
                                            />
                                            <span>
                                              ${this.engine.t("checkout.setAsDefaultPaymentMethod", "Set as my default payment method")}
                                            </span>
                                          </label>
                                        `
                                      : nothing}
                                  </div>
                                `
                              : nothing}

                            ${s.isPaymentFormInitializing
                              ? html`
                                  <div class="space-y-3" role="status" aria-label=${this.engine.t("checkout.loadingPaymentForm", "Loading payment form")}>
                                    <div class="h-12 checkout-skeleton rounded-lg"></div>
                                    <div class="grid grid-cols-2 gap-3">
                                      <div class="h-12 checkout-skeleton rounded-lg"></div>
                                      <div class="h-12 checkout-skeleton rounded-lg"></div>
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
                                  <div role="alert" class="checkout-notice checkout-notice--warning mt-3">
                                    ${noticeIcons.warning}
                                    <p>
                                      ${this.engine.t(
                                        "checkout.creditLimitWarning",
                                        "You are currently over your account credit limit. Your order may require manual approval.",
                                      )}
                                    </p>
                                  </div>
                                `
                              : nothing}

                          </div>
                        `
                      : nothing}
                  </div>
                `
              : paymentMessages.length === 0
                ? html`
                    <div class="checkout-notice checkout-notice--neutral">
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

        <!-- Order Bump Upsells -->
        ${s.upsells.orderBump.length > 0 ? this._renderOrderBumps(s.upsells.orderBump) : nothing}

        <!-- Recurring Subscription Billing Disclosure & Mandatory Consent (P5.1) -->
        ${this.engine.hasSubscriptionItems
          ? html`
              <div class="checkout-panel mt-7" data-testid="subscription-recurring-consent">
                ${this.engine.isZeroTotalTrialOrder
                  ? html`
                      <div class="checkout-notice checkout-notice--neutral mb-3" role="status" data-testid="zero-trial-notice">
                        ${this.engine.t(
                          "checkout.zeroUpfrontTrialNotice",
                          "No charge today — your payment method will be securely saved on file and charged the recurring amount when your free trial ends.",
                        )}
                      </div>
                    `
                  : nothing}
                <p class="text-sm font-semibold text-gray-900 mb-1.5">
                  ${this.engine.t("checkout.recurringSubscriptionSummary", "Recurring Subscription Summary")}
                </p>
                <ul class="list-disc ps-5 text-[0.8125rem] text-gray-700 space-y-1 mb-3.5">
                  ${this.engine.subscriptionLineItems.map(
                    (li) => {
                      const cadence = formatCheckoutRecurringCadence(
                        li.subscriptionBillingInterval,
                        li.subscriptionBillingIntervalCount,
                        (k, fb, ...args) => this.engine.t(k, fb, ...args),
                      );
                      const renewal = describeCheckoutRenewal(
                        li,
                        (k, fb, ...args) => this.engine.t(k, fb, ...args),
                        this.engine.selectedProviderAlias,
                      );
                      return html`
                        <li>
                          <strong>${li.productRootName || li.name}</strong>${li.sellingPlanName ? html` <span class="text-gray-500">(${li.sellingPlanName})</span>` : nothing} —
                          ${renewal.amount}
                          (${cadence}${(li.subscriptionTrialDays ?? 0) > 0
                            ? ` · ${this.engine.t("checkout.freeTrialDays", "{0}-day free trial", li.subscriptionTrialDays!)}`
                            : ""})${renewal.shippingNote
                            ? html`<span class="block text-gray-500">${renewal.shippingNote}</span>`
                            : nothing}
                        </li>
                      `;
                    },
                  )}
                </ul>
                <label class="checkout-check">
                  <input
                    type="checkbox"
                    autocomplete="off"
                    .checked=${s.acceptedRecurringBilling}
                    aria-invalid=${s.errors.acceptedRecurringBilling ? "true" : "false"}
                    aria-describedby=${s.errors.acceptedRecurringBilling ? "recurring-billing-error" : nothing}
                    @change=${(e: Event) =>
                      this.engine.setAcceptedRecurringBilling((e.target as HTMLInputElement).checked)}
                  />
                  <span>
                    ${this.engine.t(
                      "checkout.recurringBillingConsent",
                      "I authorize recurring charges according to the subscription schedule shown above until I cancel in my account portal.",
                    )}
                  </span>
                </label>
                ${renderFieldError("recurring-billing-error", s.errors.acceptedRecurringBilling)}
              </div>
            `
          : nothing}

        <!-- Order Terms & Conditions (last decision before the pay button) -->
        ${s.orderTerms.showCheckbox ? this._renderOrderTerms() : nothing}

        <!-- Pay button (hidden when a Widget adapter such as PayPal owns the call to action) -->
        ${!this.engine.isWidgetOwnedSubmit && !isGivenUp
          ? html`
              <div class="mt-7">
                <div class="lg:hidden flex items-baseline justify-between gap-3 mb-3">
                  <span class="text-base font-semibold text-gray-900">
                    ${s.appliedGiftCards.length > 0
                      ? this.engine.t("checkout.remainingDue", "Remaining due")
                      : this.engine.hasSubscriptionItems || this.engine.isZeroTotalTrialOrder
                        ? this.engine.t("checkout.dueToday", "Due today")
                        : this.engine.t("checkout.total", "Total")}
                  </span>
                  <span class="text-xl font-semibold text-gray-900">${totalLabel}</span>
                </div>
                <button
                  type="submit"
                  class="checkout-button-primary checkout-button-cta"
                  ?disabled=${this.engine.isBusy}
                  aria-busy=${isSubmitting ? "true" : "false"}
                >
                  ${isSubmitting
                    ? html`
                        ${spinnerIcon()}
                        <span>${this.engine.t("checkout.processingPayment", "Processing payment...")}</span>
                      `
                    : isZeroTotal
                      ? html`<span>${this.engine.t("checkout.completeOrder", "Complete Order")}</span>`
                      : this.engine.isZeroTotalTrialOrder
                        ? html`<span>${this.engine.t("checkout.startFreeTrial", "Start Free Trial")}</span>`
                        : html`<span>${this.engine.formatPayButtonLabel(totalLabel)}</span>`}
                </button>
              </div>
            `
          : nothing}
      </section>
    `;
  }

  private async _payAnotherWay(): Promise<void> {
    await this.engine.payAnotherWay();
    await this.updateComplete;
    // The button is gone once payment is possible again, so keep keyboard focus in this section
    const target =
      this.querySelector<HTMLElement>("[data-pay-another-way] button") ??
      this.querySelector<HTMLElement>('.checkout-choice--selected input[type="radio"]') ??
      this.querySelector<HTMLElement>("#checkout-payment-heading");
    if (target?.id === "checkout-payment-heading") {
      target.setAttribute("tabindex", "-1");
    }
    target?.focus({ preventScroll: true });
  }

  private async _retryPaymentForm(): Promise<void> {
    await this.engine.initializeSelectedPaymentForm();
    await this.updateComplete;
    // The notice (and this button) is re-rendered while the form loads. If it failed again, hand focus back
    // to the retry action so keyboard users are not dropped at the top of the page.
    this.querySelector<HTMLButtonElement>("[data-payment-retry]")?.focus();
  }

  private _rowClasses(
    isSelected: boolean,
    isFirst: boolean,
    isLast: boolean,
    isDisabled = false,
    isStatic = false,
  ): string {
    return [
      "checkout-choice",
      isStatic ? "checkout-choice--static" : isSelected ? "checkout-choice--selected" : "",
      isFirst ? "checkout-choice--first" : "",
      isLast ? "checkout-choice--last" : "",
      isDisabled ? "checkout-choice--disabled" : "",
    ]
      .filter(Boolean)
      .join(" ");
  }

  private _renderSavedMethodRow(
    saved: StorefrontSavedMethodDto,
    rowIndex: number,
    isFirst: boolean,
    isLast: boolean,
    isSingleChoice: boolean,
  ): TemplateResult {
    const s = this.engine.state;
    const isSelected = s.selectedSavedMethodId === saved.id;
    const isPaying = this.engine.isPaying;
    const safeIcon = saved.iconHtml ? sanitizeIconHtml(saved.iconHtml) : "";
    // Only drop the radio once the lone method really is the active one; otherwise it must stay selectable.
    const isStatic = isSingleChoice && isSelected && !saved.isExpired;
    const body = html`
        <div class="flex-1 min-w-0">
          <div class="flex flex-wrap items-center gap-x-2 gap-y-1">
            <span class="checkout-choice-title">${saved.displayLabel}</span>
            ${saved.isDefault
              ? html`<span class="checkout-badge">${this.engine.t("checkout.default", "Default")}</span>`
              : nothing}
            ${saved.isExpired
              ? html`<span class="checkout-badge checkout-badge--danger">${this.engine.t("checkout.expired", "Expired")}</span>`
              : nothing}
          </div>
          ${saved.expiryFormatted
            ? html`<p class="checkout-choice-description">${this.engine.t("checkout.expiresOn", "Expires {0}", saved.expiryFormatted)}</p>`
            : nothing}
        </div>
        ${safeIcon ? html`<span class="checkout-choice-icon">${unsafeHTML(safeIcon)}</span>` : nothing}
    `;

    if (isStatic) {
      return html`
        <div style="order: ${rowIndex * 2}" class=${this._rowClasses(isSelected, isFirst, isLast, false, true)}>${body}</div>
      `;
    }

    return html`
      <label
        style="order: ${rowIndex * 2}"
        class=${this._rowClasses(isSelected, isFirst, isLast, saved.isExpired || (isPaying && !isSelected))}
      >
        <input
          type="radio"
          autocomplete="off"
          name="checkout-payment-choice"
          .value=${`saved:${saved.id}`}
          .checked=${isSelected}
          ?disabled=${saved.isExpired || isPaying}
          @change=${() => void this.engine.selectSavedPaymentMethod(saved.id)}
        />
        ${body}
      </label>
    `;
  }

  /** Why the payment form is not there yet. */
  private _describeWhatPaymentNeeds(): string {
    const engine = this.engine;
    if (engine.hasStockErrors) {
      return engine.t(
        "checkout.outOfStockSubmitError",
        "One or more items in your order are out of stock or unavailable. Please remove them to continue.",
      );
    }
    if (!engine.allItemsShippable) {
      return engine.t("checkout.unshippableSubmitError", "One or more items cannot be shipped to your selected address.");
    }
    return engine.state.requiresShipping && engine.state.billingSameAsShipping
      ? engine.t(
          "checkout.completeDetailsForPayment",
          "Complete your contact email and delivery address above to load the secure payment form.",
        )
      : engine.t(
          "checkout.completeAddressDetailsForPayment",
          "Complete your contact email and address details above to load the secure payment form.",
        );
  }

  private _renderPaymentMethodRow(
    method: PaymentMethodDto,
    rowIndex: number,
    isFirst: boolean,
    isLast: boolean,
    isSingleChoice: boolean,
  ): TemplateResult {
    const s = this.engine.state;
    const key = `${method.providerAlias}:${method.methodAlias || ""}`;
    const isSelected = !s.selectedSavedMethodId && s.selectedPaymentMethodKey === key;
    const isPaying = this.engine.isPaying;
    const iconHtml = this.engine.paymentHost.getMethodIcon(method);
    // Merchant-configured method colours: rows draw their outline with a ring, so map border colour onto it.
    const customStyle = this.engine.paymentHost
      .getMethodStyle(method, isSelected)
      .replace(/border-color:\s*([^;]+)/, "box-shadow: 0 0 0 1px $1");
    const hasCustomTextColor = Boolean(
      isSelected ? method.checkoutStyle?.selectedTextColor || method.checkoutStyle?.textColor : method.checkoutStyle?.textColor,
    );

    // Only drop the radio once the lone method really is the active one; otherwise it must stay selectable.
    const isStatic = isSingleChoice && isSelected;
    const rowStyle = `order: ${rowIndex * 2}${customStyle ? `; ${customStyle}` : ""}`;
    const body = html`
        <div class="flex-1 min-w-0">
          <div class="flex flex-wrap items-center gap-x-2 gap-y-1">
            <span class="checkout-choice-title" style=${hasCustomTextColor ? "color: inherit" : nothing}>${method.displayName}</span>
            ${method.formattedFeeLabel
              ? html`<span class="checkout-badge">${method.formattedFeeLabel}</span>`
              : nothing}
          </div>
          ${method.description
            ? html`<p class="checkout-choice-description" style=${hasCustomTextColor ? "color: inherit; opacity: 0.8" : nothing}>${method.description}</p>`
            : nothing}
        </div>
        ${iconHtml ? html`<span class="checkout-choice-icon">${unsafeHTML(iconHtml)}</span>` : nothing}
    `;

    if (isStatic) {
      return html`<div style=${rowStyle} class=${this._rowClasses(isSelected, isFirst, isLast, false, true)}>${body}</div>`;
    }

    return html`
      <label style=${rowStyle} class=${this._rowClasses(isSelected, isFirst, isLast, isPaying && !isSelected)}>
        <input
          type="radio"
          autocomplete="off"
          name="checkout-payment-choice"
          .value=${key}
          .checked=${isSelected}
          ?disabled=${isPaying}
          @change=${() => void this.engine.selectPaymentMethod(method)}
        />
        ${body}
      </label>
    `;
  }

  private _renderOrderBumps(bumps: UpsellSuggestionDto[]): TemplateResult {
    const s = this.engine.state;
    return html`
      <div class="mt-7 space-y-3" role="group" aria-label=${this.engine.t("checkout.recommendedAddOns", "Recommended add-ons")}>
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
              class="rounded-xl border border-dashed border-accent/50 bg-accent/5 p-4 space-y-3"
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
                      class="flex items-start gap-3 rounded-lg bg-surface border border-gray-200 p-3"
                      style=${cardStyle || nothing}
                    >
                      <input
                        type="checkbox"
                        autocomplete="off"
                        class="mt-0.5 w-[1.125rem] h-[1.125rem] flex-shrink-0 cursor-pointer disabled:cursor-not-allowed"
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
                              class="w-12 h-12 rounded-md object-cover border border-gray-200 flex-shrink-0"
                            />
                          `
                        : nothing}
                      <div class="flex-1 min-w-0">
                        <div class="flex flex-wrap items-center gap-2">
                          <p class="text-sm font-medium text-gray-900" style=${nameStyle || nothing}>${product.name}</p>
                          ${isBusy
                            ? html`<span class="text-xs text-gray-500">${isChecked ? this.engine.t("checkout.removing", "Removing...") : this.engine.t("checkout.adding", "Adding...")}</span>`
                            : isChecked
                              ? html`<span class="checkout-badge checkout-badge--success">${this.engine.t("checkout.added", "Added")}</span>`
                              : nothing}
                        </div>
                        <div class="flex items-baseline gap-2 mt-0.5">
                          <span class="text-sm font-semibold text-gray-900" style=${priceStyle || nothing}>${displayPrice}</span>
                          ${showPreviousPrice
                            ? html`<span class="text-xs text-gray-500 line-through">${product.formattedPreviousPrice}</span>`
                            : nothing}
                        </div>
                        ${product.hasVariants && product.variants && product.variants.length > 0
                          ? html`
                              <div class="checkout-select mt-2">
                              <select
                                aria-label=${this.engine.t("checkout.selectOptionFor", "Select option for {0}", product.name)}
                                class="checkout-input-compact"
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
                              ${selectChevronIcon}
                              </div>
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
      <div class="mt-7">
        <label class="checkout-check">
          <input
            type="checkbox"
            autocomplete="off"
            .checked=${s.acceptedTerms}
            ?required=${s.orderTerms.checkboxRequired}
            @change=${(e: Event) => this.engine.setAcceptedTerms((e.target as HTMLInputElement).checked)}
            aria-required=${s.orderTerms.checkboxRequired ? "true" : "false"}
            aria-invalid=${termsError ? "true" : "false"}
            aria-describedby=${termsError ? "checkout-terms-error" : nothing}
          />
          <span>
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
          </span>
        </label>
        ${renderFieldError("checkout-terms-error", termsError)}
      </div>
    `;
  }
}

declare global {
  interface HTMLElementTagNameMap {
    "merchello-payment-section": MerchelloPaymentSectionElement;
  }
}
