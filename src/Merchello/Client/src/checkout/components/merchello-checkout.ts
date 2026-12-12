import { html, nothing, type TemplateResult } from "lit";
import { customElement, property, state } from "lit/decorators.js";
import { CheckoutEngine } from "../engine/checkout-engine.js";
import type { CheckoutInitialPayload, UpsellSuggestionDto } from "../types/checkout.types.js";
import { formatCurrency } from "../utils/formatting.js";
import { buildUpsellElementStyle, isValidRedirectUrl } from "../utils/security.js";
import { LightDomElement } from "./light-dom-element.js";
import "./merchello-address-form.js";
import "./merchello-contact-section.js";
import "./merchello-express-checkout.js";
import "./merchello-forgot-password-modal.js";
import "./merchello-order-summary.js";
import "./merchello-payment-section.js";
import "./merchello-shipping-section.js";
import "./merchello-terms-modal.js";

@customElement("merchello-checkout")
export class MerchelloCheckoutElement extends LightDomElement {
  @property({ attribute: false })
  public engine: CheckoutEngine | null = null;

  @property({ type: String, attribute: "data-script-id" })
  public dataScriptId = "checkout-initial-data";

  @state()
  private _bootError = "";

  private _unsubscribe: (() => void) | null = null;
  private _ownsEngine = false;
  private _customSlots: Record<string, HTMLElement[]> = {};
  private _slotsCaptured = false;

  private readonly _handlePageShow = (event: PageTransitionEvent): void => {
    if (!this.engine) {
      return;
    }
    if (event.persisted || this.engine.state.phase === "redirecting") {
      void this.engine.recoverFromBfcache();
    }
  };

  public override connectedCallback(): void {
    // Capture optional Razor-injected customization slots BEFORE Lit renders into Light DOM
    if (!this._slotsCaptured) {
      this._captureCustomSlots();
      this._slotsCaptured = true;
    }
    super.connectedCallback();
    window.removeEventListener("pageshow", this._handlePageShow);
    window.addEventListener("pageshow", this._handlePageShow);
    if (!this.engine) {
      this._hydrateFromInitialScript();
    }
    if (this.engine) {
      this._attachEngine(this.engine);
      if (this._ownsEngine) {
        void this.engine.bootstrap();
      }
    }
  }

  private _captureCustomSlots(): void {
    const children = Array.from(this.children);
    for (const child of children) {
      if (!(child instanceof HTMLElement)) continue;
      const slotName = (child.getAttribute("data-checkout-slot") || child.getAttribute("slot") || "").trim();
      if (!slotName) continue;
      if (!this._customSlots[slotName]) {
        this._customSlots[slotName] = [];
      }
      child.remove();
      this._customSlots[slotName].push(child);
    }
  }

  private _renderSlot(slotName: string): HTMLElement[] | typeof nothing {
    const nodes = this._customSlots[slotName];
    return nodes && nodes.length > 0 ? nodes : nothing;
  }

  public override disconnectedCallback(): void {
    super.disconnectedCallback();
    window.removeEventListener("pageshow", this._handlePageShow);
    this._unsubscribe?.();
    this._unsubscribe = null;
    if (this._ownsEngine && this.engine) {
      this.engine.dispose();
    }
  }

  private _hydrateFromInitialScript(): void {
    const scriptEl = document.getElementById(this.dataScriptId);
    if (!scriptEl?.textContent) {
      this._bootError = "Checkout data could not be loaded. Please refresh the page.";
      return;
    }

    try {
      const payload = JSON.parse(scriptEl.textContent) as CheckoutInitialPayload;
      this.engine = new CheckoutEngine(payload);
      this._ownsEngine = true;
    } catch (error) {
      console.error("[merchello-checkout] Failed to parse initial payload:", error);
      this._bootError = "Checkout initialization failed. Please refresh the page.";
    }
  }

  private _attachEngine(engine: CheckoutEngine): void {
    this._unsubscribe?.();
    this._unsubscribe = engine.subscribe(() => {
      this.requestUpdate();
      // Trigger child re-renders since children share engine reference
      this.querySelectorAll<LightDomElement>(
        "merchello-contact-section, merchello-address-form, merchello-shipping-section, merchello-payment-section, merchello-order-summary, merchello-terms-modal, merchello-forgot-password-modal",
      ).forEach((child) => child.requestUpdate());
    });
  }

  public override updated(): void {
    if (this.engine && this.engine.showInterstitial) {
      this.engine.markUpsellSurfaceVisible("interstitial");
    }
  }

  private async _onFormSubmit(event: Event): Promise<void> {
    event.preventDefault();
    if (!this.engine) return;
    await this.engine.submitOrder();
    await this.updateComplete;
    const childUpdates = Array.from(
      this.querySelectorAll<LightDomElement>(
        "merchello-contact-section, merchello-address-form, merchello-shipping-section, merchello-payment-section",
      ),
    ).map((child) => child.updateComplete);
    await Promise.allSettled(childUpdates);

    const s = this.engine?.state;
    if (!s) return;
    const firstInvalid = this.querySelector<HTMLElement>('[aria-invalid="true"]');
    if (firstInvalid) {
      firstInvalid.scrollIntoView({ behavior: "smooth", block: "center" });
      firstInvalid.focus();
    } else if (s.paymentError) {
      const paymentHeading = this.querySelector<HTMLElement>("#checkout-payment-heading");
      paymentHeading?.scrollIntoView({ behavior: "smooth", block: "center" });
    } else if (s.generalError) {
      const firstAlert = this.querySelector<HTMLElement>('[role="alert"]');
      firstAlert?.scrollIntoView({ behavior: "smooth", block: "center" });
    }
  }

  private _resolveStoreHomeUrl(): string {
    const candidate =
      this.engine?.paymentHost.storeHomeUrl?.trim() ||
      window.MerchelloPayment?.storeHomeUrl?.trim() ||
      "/";
    return isValidRedirectUrl(candidate, { allowExternal: false }) ? candidate : "/";
  }

  protected override render(): TemplateResult {
    const storeHomeUrl = this._resolveStoreHomeUrl();

    if (this._bootError) {
      return html`
        <div role="alert" class="w-full max-w-lg mx-auto my-12 rounded-xl border border-red-200 bg-red-50 p-6 text-center">
          <p class="text-sm font-medium text-red-800">${this._bootError}</p>
          <a href=${storeHomeUrl} class="mt-4 inline-block text-sm text-accent underline">Return to store</a>
        </div>
      `;
    }

    if (!this.engine) {
      return html`
        <div class="w-full py-10 space-y-4">
          <div class="h-12 checkout-skeleton rounded-lg"></div>
          <div class="h-40 checkout-skeleton rounded-lg"></div>
          <div class="h-40 checkout-skeleton rounded-lg"></div>
        </div>
      `;
    }

    const s = this.engine.state;
    if (s.basket.isEmpty || s.basket.lineItems.length === 0) {
      return html`
        <div role="status" class="w-full max-w-lg mx-auto my-12 rounded-xl border border-gray-200 bg-white p-8 text-center">
          <h2 class="font-heading text-xl font-semibold text-gray-900">
            ${this.engine.t("checkout.emptyBasketTitle", "Your basket is empty")}
          </h2>
          <p class="mt-2 text-sm text-gray-600">
            ${this.engine.t("checkout.emptyBasketMessage", "Add items to your basket before checking out.")}
          </p>
          <a href=${storeHomeUrl} class="mt-5 inline-flex items-center justify-center checkout-button-primary px-6 py-2.5 text-sm font-medium">
            ${this.engine.t("checkout.returnToStore", "Return to store")}
          </a>
        </div>
      `;
    }

    const isSubmitting = s.phase === "submitting" || s.phase === "redirecting";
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
    const showInterstitial = this.engine.showInterstitial;
    const showMobilePayBar = !showInterstitial && !this.engine.isWidgetOwnedSubmit;

    return html`
      <!-- Accessible screen reader announcements -->
      <div class="checkout-announcements" role="status" aria-live="polite" aria-atomic="true">
        ${s.announcement}
      </div>

      <div class="lg:grow lg:shrink-0 w-full grid grid-cols-1 lg:grid-cols-12 gap-0">
        <!-- Right Column on Desktop / TOP Collapsible Summary on Mobile -->
        <aside
          aria-label=${this.engine.t("checkout.orderSummary", "Order summary")}
          class="order-first lg:order-last lg:col-span-5 relative lg:isolate lg:border-s checkout-summary-border"
        >
          <div
            class="hidden lg:block absolute inset-y-0 start-0 w-[200vw] checkout-summary-bg -z-10 pointer-events-none"
            aria-hidden="true"
          ></div>
          <div class="lg:ps-8 lg:pt-8 lg:pb-10 lg:pe-2 lg:sticky lg:top-6">
            <merchello-order-summary .engine=${this.engine}></merchello-order-summary>
            ${this._renderSlot("summary-footer")}
          </div>
        </aside>

        <!-- Left Column: Delivery-First Checkout Flow -->
        <div class="order-last lg:order-first lg:col-span-7 pt-6 lg:pt-8 lg:pe-10 ${showMobilePayBar ? "pb-32 lg:pb-10" : "pb-10"}">
          <!-- Abandoned Cart Recovery Banner -->
          ${s.recoveryNotice || s.recoveryWarnings.length > 0
            ? html`
                <div
                  role="status"
                  class="mb-6 rounded-xl border ${s.recoveryWarnings.length > 0
                    ? "border-amber-200 bg-amber-50"
                    : "border-blue-200 bg-blue-50"} p-4 flex items-start justify-between gap-3"
                >
                  <div class="space-y-1">
                    ${s.recoveryNotice
                      ? html`<p class="text-sm font-medium ${s.recoveryWarnings.length > 0 ? "text-amber-900" : "text-blue-900"}">${s.recoveryNotice}</p>`
                      : nothing}
                    ${s.recoveryWarnings.length > 0
                      ? html`
                          <ul class="list-disc ps-4 space-y-0.5 text-xs text-amber-800">
                            ${s.recoveryWarnings.map((warning) => html`<li>${warning}</li>`)}
                          </ul>
                        `
                      : nothing}
                  </div>
                  <button
                    type="button"
                    @click=${() => this.engine!.dismissRecoveryNotice()}
                    aria-label=${this.engine.t("checkout.dismissRecoveryNotice", "Dismiss recovery notice")}
                    class="flex-shrink-0 text-gray-500 hover:text-gray-800"
                  >
                    <svg class="w-4 h-4" fill="none" stroke="currentColor" viewBox="0 0 24 24" aria-hidden="true">
                      <path stroke-linecap="round" stroke-linejoin="round" stroke-width="2" d="M6 18L18 6M6 6l12 12"></path>
                    </svg>
                  </button>
                </div>
              `
            : nothing}

          <!-- General Error Banner (shown on both interstitial and checkout form) -->
          ${s.generalError
            ? html`
                <div role="alert" class="mb-6 rounded-xl border border-red-200 bg-red-50 p-4 flex items-start gap-2.5">
                  <svg class="w-5 h-5 text-red-600 flex-shrink-0 mt-0.5" fill="none" stroke="currentColor" viewBox="0 0 24 24" aria-hidden="true">
                    <path stroke-linecap="round" stroke-linejoin="round" stroke-width="2" d="M12 8v4m0 4h.01M21 12a9 9 0 11-18 0 9 9 0 0118 0z"></path>
                  </svg>
                  <p class="text-sm text-red-800">${s.generalError}</p>
                </div>
              `
            : nothing}

          ${showInterstitial
            ? this._renderInterstitialUpsells(s.upsells.interstitial)
            : html`
                <!-- 1. Express Checkout (Apple Pay, Google Pay, PayPal, Link — hidden for zero-total orders) -->
                ${!this.engine.isZeroTotalOrder
                  ? html`<merchello-express-checkout .engine=${this.engine}></merchello-express-checkout>`
                  : nothing}

                <!-- Main Checkout Form -->
                <form @submit=${(e: Event) => this._onFormSubmit(e)} novalidate>
                  ${this._renderSlot("before-contact")}

                  <!-- 2. Contact & Account -->
                  <merchello-contact-section .engine=${this.engine}></merchello-contact-section>

                  <!-- 3. Delivery Address (Shopify Delivery-first — hidden when no shipping is required) -->
                  ${s.requiresShipping
                    ? html`
                        <section class="checkout-section" aria-labelledby="checkout-delivery-heading">
                          <h2 id="checkout-delivery-heading" class="font-heading text-lg font-semibold text-gray-900 mb-3">
                            ${this.engine.t("checkout.delivery", "Delivery")}
                          </h2>
                          ${s.isLoggedIn && s.savedAddresses.length > 0
                            ? html`
                                <div class="mb-3">
                                  <label for="checkout-saved-shipping-address" class="block text-xs font-medium text-gray-600 mb-1">
                                    ${this.engine.t("checkout.useSavedAddress", "Use a saved address")}
                                  </label>
                                  <select
                                    id="checkout-saved-shipping-address"
                                    class="checkout-input-compact bg-white w-full"
                                    @change=${(e: Event) => {
                                      const selectEl = e.target as HTMLSelectElement;
                                      const val = selectEl.value;
                                      if (val) {
                                        void this.engine!.applySavedAddress("shipping", val);
                                        selectEl.value = "";
                                      }
                                    }}
                                  >
                                    <option value="">${this.engine.t("checkout.selectSavedAddress", "Select a saved address...")}</option>
                                    ${s.savedAddresses.map(
                                      (addr) => html`
                                        <option value=${addr.id}>
                                          ${addr.label || addr.name || addr.addressOne || this.engine!.t("checkout.savedAddress", "Saved address")} — ${[addr.addressOne, addr.townCity, addr.postalCode].filter(Boolean).join(", ")}
                                        </option>
                                      `,
                                    )}
                                  </select>
                                </div>
                              `
                            : nothing}
                          <merchello-address-form
                            .engine=${this.engine}
                            addressType="shipping"
                            ?requirePhone=${s.billingSameAsShipping && s.isBillingPhoneRequired}
                          ></merchello-address-form>
                        </section>
                      `
                    : nothing}

                  ${this._renderSlot("after-delivery")}

                  <!-- 4. Shipping Method (multi-warehouse + delivery date picker, or instant digital callout) -->
                  <merchello-shipping-section .engine=${this.engine}></merchello-shipping-section>

                  ${this._renderSlot("after-shipping")}

                  <!-- 5. Payment, Saved Methods, Billing Address, Order Bumps & Terms -->
                  <merchello-payment-section .engine=${this.engine}></merchello-payment-section>

                  ${this._renderSlot("after-payment")}
                </form>
              `}
        </div>
      </div>

      <!-- Mobile Sticky Action Bar -->
      ${showMobilePayBar
        ? html`
            <div class="checkout-sticky-actions lg:hidden">
              <div class="flex items-center justify-between mb-2">
                <span class="text-sm text-gray-600">
                  ${s.appliedGiftCards.length > 0
                    ? this.engine.t("checkout.remainingDue", "Remaining due")
                    : this.engine.t("checkout.total", "Total")}
                </span>
                <span class="text-lg font-semibold text-gray-900">${totalLabel}</span>
              </div>
              <button
                type="button"
                @click=${(e: Event) => this._onFormSubmit(e)}
                class="w-full checkout-button-primary py-3 text-base font-semibold"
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
                        <span>${this.engine.t("checkout.processing", "Processing...")}</span>
                      </span>
                    `
                  : this.engine.isZeroTotalOrder
                    ? html`<span>${this.engine.t("checkout.completeOrder", "Complete Order")}</span>`
                    : html`<span>${this.engine.formatPayButtonLabel(totalLabel)}</span>`}
              </button>
            </div>
          `
        : nothing}

      <!-- Modals -->
      <merchello-terms-modal .engine=${this.engine}></merchello-terms-modal>
      <merchello-forgot-password-modal .engine=${this.engine}></merchello-forgot-password-modal>
    `;
  }

  private _renderInterstitialUpsells(suggestions: UpsellSuggestionDto[]): TemplateResult {
    const s = this.engine!.state;
    const visibleSuggestions = suggestions.filter(
      (u) => u.products.length > 0 || Boolean(u.message?.trim()),
    );
    const firstSecondaryStyle = buildUpsellElementStyle(
      visibleSuggestions[0]?.displayStyles?.checkoutInterstitial?.secondaryButton,
    );

    return html`
      <section class="space-y-6" aria-label=${this.engine!.t("checkout.beforeYouCheckout", "Before you checkout")}>
        ${visibleSuggestions.map((suggestion) => {
          const surface = suggestion.displayStyles?.checkoutInterstitial;
          const containerStyle = buildUpsellElementStyle(surface?.container);
          const headingStyle = buildUpsellElementStyle(surface?.heading);
          const messageStyle = buildUpsellElementStyle(surface?.message);
          const cardStyle = buildUpsellElementStyle(surface?.productCard);
          const nameStyle = buildUpsellElementStyle(surface?.productName);
          const priceStyle = buildUpsellElementStyle(surface?.productPrice);
          const selectStyle = buildUpsellElementStyle(surface?.variantSelector);
          const buttonStyle = buildUpsellElementStyle(surface?.button);

          return html`
            <div
              class="space-y-3 ${containerStyle ? "rounded-xl p-4" : ""}"
              style=${containerStyle || nothing}
            >
              <div>
                <h2 class="font-heading text-xl font-semibold text-gray-900" style=${headingStyle || nothing}>
                  ${suggestion.heading || this.engine!.t("checkout.beforeYouCheckout", "Before you checkout")}
                </h2>
                ${suggestion.message
                  ? html`<p class="text-sm text-gray-600 mt-1" style=${messageStyle || nothing}>${suggestion.message}</p>`
                  : nothing}
              </div>

              ${suggestion.products.length > 0
                ? html`
                    <div class="grid grid-cols-1 sm:grid-cols-2 gap-4">
                      ${suggestion.products.map((product) => {
                        const isAdded =
                          Boolean(this.engine!.findMatchingBasketLineItem(product)) ||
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
                            class="rounded-xl border border-gray-200 bg-white p-4 flex flex-col gap-3"
                            style=${cardStyle || nothing}
                          >
                            ${product.imageUrl
                              ? html`
                                  <div class="w-full h-36 rounded-lg overflow-hidden bg-gray-50">
                                    <img src=${product.imageUrl} alt=${product.name} class="w-full h-full object-cover" />
                                  </div>
                                `
                              : nothing}
                            <div class="flex-1">
                              <h3 class="text-sm font-semibold text-gray-900" style=${nameStyle || nothing}>${product.name}</h3>
                              <div class="flex items-baseline gap-2 mt-1">
                                <span class="text-base font-semibold text-gray-900" style=${priceStyle || nothing}>${displayPrice}</span>
                                ${showPreviousPrice
                                  ? html`<span class="text-xs text-gray-400 line-through">${product.formattedPreviousPrice}</span>`
                                  : nothing}
                              </div>
                              ${product.hasVariants && product.variants && product.variants.length > 0
                                ? html`
                                    <select
                                      aria-label=${this.engine!.t("checkout.selectOptionFor", "Select option for {0}", product.name)}
                                      class="checkout-input-compact mt-2 text-xs"
                                      style=${selectStyle || nothing}
                                      .value=${selectedVariant}
                                      @change=${(e: Event) =>
                                        this.engine!.selectUpsellVariant(
                                          product.productRootId,
                                          (e.target as HTMLSelectElement).value,
                                        )}
                                    >
                                      <option value="">${this.engine!.t("checkout.selectOption", "Select option")}</option>
                                      ${product.variants.map(
                                        (v) => html`
                                          <option value=${v.productId} ?disabled=${!v.availableForPurchase}>
                                            ${v.name} — ${v.formattedPrice}${v.availableForPurchase ? "" : ` (${this.engine!.t("checkout.outOfStock", "Out of stock")})`}
                                          </option>
                                        `,
                                      )}
                                    </select>
                                  `
                                : nothing}
                            </div>
                            <button
                              type="button"
                              ?disabled=${!canAdd || isAdding}
                              @click=${() => void this.engine!.addUpsellProduct(product, suggestion.upsellRuleId)}
                              style=${!isAdded && buttonStyle ? buttonStyle : nothing}
                              class="w-full checkout-button-primary py-2 text-sm"
                            >
                              ${isAdded
                                ? this.engine!.t("checkout.addedToOrder", "Added to order")
                                : isAdding
                                  ? this.engine!.t("checkout.adding", "Adding...")
                                  : this.engine!.t("checkout.addToOrder", "Add to order")}
                            </button>
                          </div>
                        `;
                      })}
                    </div>
                  `
                : nothing}
            </div>
          `;
        })}

        <div class="pt-4 border-t border-gray-200">
          <button
            type="button"
            @click=${() => this.engine!.dismissInterstitial()}
            style=${firstSecondaryStyle || nothing}
            class="w-full checkout-button-secondary py-3 text-sm"
          >
            ${this.engine!.t("checkout.continueToCheckout", "Continue to checkout")}
          </button>
        </div>
      </section>
    `;
  }
}

declare global {
  interface HTMLElementTagNameMap {
    "merchello-checkout": MerchelloCheckoutElement;
  }
}
