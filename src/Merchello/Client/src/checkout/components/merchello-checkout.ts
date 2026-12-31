import { html, nothing, type TemplateResult } from "lit";
import { customElement, property, state } from "lit/decorators.js";
import { CheckoutEngine } from "../engine/checkout-engine.js";
import type { CheckoutInitialPayload, CheckoutShippingOptionDto, UpsellSuggestionDto, WarehousePickupHoursEntryDto } from "../types/checkout.types.js";
import { findMatchingSavedAddressId } from "../utils/saved-addresses.js";
import { buildUpsellElementStyle, isValidRedirectUrl } from "../utils/security.js";
import { noticeIcons, renderSelectField, selectChevronIcon } from "./form-fields.js";
import { renderStopWaitingNotice } from "./stop-waiting-notice.js";
import { LightDomElement } from "./light-dom-element.js";
import "./merchello-address-form.js";
import "./merchello-contact-section.js";
import "./merchello-express-checkout.js";
import "./merchello-forgot-password-modal.js";
import "./merchello-order-notes-section.js";
import "./merchello-order-summary.js";
import "./merchello-billing-section.js";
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
  private _isLocked = false;
  private _focusBeforeLock: HTMLElement | null = null;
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
        "merchello-contact-section, merchello-address-form, merchello-shipping-section, merchello-order-notes-section, merchello-billing-section, merchello-payment-section, merchello-order-summary, merchello-terms-modal, merchello-forgot-password-modal",
      ).forEach((child) => child.requestUpdate());
    });
  }

  protected override willUpdate(): void {
    const isLocked = Boolean(this.engine?.isPaying);
    if (isLocked && !this._isLocked) {
      this._keepFocusWhileLocked();
    }
  }

  public override updated(): void {
    if (this.engine && this.engine.showInterstitial) {
      this.engine.markUpsellSurfaceVisible("interstitial");
    }
    const wasLocked = this._isLocked;
    this._isLocked = Boolean(this.engine?.isPaying);
    if (wasLocked && !this._isLocked) {
      void this._restoreFocusAfterPayment();
    }
  }

  /** A locked section or a disabled Pay button drops keyboard focus to the top of the page, so move it first. */
  private _keepFocusWhileLocked(): void {
    const active = document.activeElement;
    this._focusBeforeLock = active instanceof HTMLElement && this.contains(active) ? active : null;
    if (this._focusBeforeLock?.closest("[data-payment-lock], button[type=submit], .checkout-choice")) {
      this._focusPaymentHeading();
    }
  }

  private _focusPaymentHeading(): void {
    const heading = this.querySelector<HTMLElement>("#checkout-payment-heading");
    heading?.setAttribute("tabindex", "-1");
    heading?.focus({ preventScroll: true });
  }

  /** After a payment ended without leaving the page: to the reason, or back to where the shopper was. */
  private async _restoreFocusAfterPayment(): Promise<void> {
    await Promise.allSettled(Array.from(this.querySelectorAll<LightDomElement>("merchello-payment-section")).map((c) => c.updateComplete));
    const active = document.activeElement;
    const isFocusLost = !active || active === document.body || active.id === "checkout-payment-heading";
    if (!this.engine || this.engine.isPaying || !isFocusLost) {
      return;
    }
    if (this.engine.isPaymentGivenUp) {
      this.querySelector("[data-pay-another-way]")?.scrollIntoView({ behavior: this._scrollBehavior, block: "center" });
      this._focusPaymentHeading(); // The warning and its button come next
      return;
    }
    if (this.engine.state.paymentError || this.engine.state.generalError) {
      const reason = this.querySelector<HTMLElement>("[data-checkout-error-anchor]");
      reason?.scrollIntoView({ behavior: this._scrollBehavior, block: "center" });
      reason?.focus({ preventScroll: true });
      return;
    }
    this._focusBeforeLock?.focus({ preventScroll: true });
    if (!this._focusBeforeLock || document.activeElement !== this._focusBeforeLock) {
      this._focusPaymentHeading(); // Gone, or a Pay button that is still disabled while the form reloads
    }
  }

  private get _scrollBehavior(): ScrollBehavior {
    return window.matchMedia?.("(prefers-reduced-motion: reduce)").matches ? "auto" : "smooth";
  }

  private async _onFormSubmit(event: Event): Promise<void> {
    event.preventDefault();
    if (!this.engine) return;
    await this.engine.submitOrder();
    await this.updateComplete;
    const childUpdates = Array.from(
      this.querySelectorAll<LightDomElement>(
        "merchello-contact-section, merchello-address-form, merchello-shipping-section, merchello-order-notes-section, merchello-billing-section, merchello-payment-section",
      ),
    ).map((child) => child.updateComplete);
    await Promise.allSettled(childUpdates);

    const s = this.engine?.state;
    if (!s) return;
    const behavior = this._scrollBehavior;

    // 1. First invalid field (document order) — focus it so the shopper can fix it immediately.
    // Scoped to the form: the order summary (discount / gift card inputs) precedes it in the DOM and
    // must never steal focus from the field that actually blocked the order.
    const firstInvalid = this.querySelector<HTMLElement>('form [aria-invalid="true"]');
    if (firstInvalid) {
      firstInvalid.scrollIntoView({ behavior, block: "center" });
      firstInvalid.focus({ preventScroll: true });
      return;
    }

    // 2. Section-level problem (no shipping method, no payment method, payment declined) — shown inside its section.
    // 3. Anything else lands in the banner at the top of the form.
    if (!s.paymentError && !s.generalError) return;
    const anchor =
      this.querySelector<HTMLElement>("[data-checkout-error-anchor]") ??
      this.querySelector<HTMLElement>('[role="alert"]');
    anchor?.scrollIntoView({ behavior, block: "center" });
    // The pay button drops focus while it is disabled for the attempt. Put it on the message so keyboard
    // and screen reader users carry on from the section they need to fix, not from the top of the page.
    anchor?.focus({ preventScroll: true });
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
        <div role="alert" class="w-full max-w-lg mx-auto my-12 px-4 text-center">
          <div class="checkout-notice checkout-notice--error text-start">
            ${noticeIcons.error}
            <p class="font-medium">${this._bootError}</p>
          </div>
          <a href=${storeHomeUrl} class="mt-5 inline-flex checkout-link">Return to store</a>
        </div>
      `;
    }

    if (!this.engine) {
      return html`
        <div class="w-full py-10 space-y-4" aria-hidden="true">
          <div class="h-14 checkout-skeleton rounded-lg"></div>
          <div class="h-40 checkout-skeleton rounded-lg"></div>
          <div class="h-40 checkout-skeleton rounded-lg"></div>
        </div>
      `;
    }

    const s = this.engine.state;
    const shippableSavedAddresses = s.savedAddresses.filter((addr) => {
      const isBillingOnly = ["1", "billing"].includes(String(addr.addressType).toLowerCase());
      if (isBillingOnly) {
        return false;
      }
      if (s.shippingCountries.length === 0) {
        return true;
      }
      const code = (addr.countryCode ?? "").trim().toUpperCase();
      return Boolean(code) && s.shippingCountries.some((c) => c.code.toUpperCase() === code);
    });
    const savedShippingAddressId = findMatchingSavedAddressId(shippableSavedAddresses, s.shippingAddress);
    if (s.basket.isEmpty || s.basket.lineItems.length === 0) {
      const isPaymentUnclear = this.engine.isPaymentGivenUp || s.phase === "redirecting";
      return html`
        <div role="status" class="w-full max-w-md mx-auto my-16 px-4 text-center">
          <div class="mx-auto mb-5 flex h-14 w-14 items-center justify-center rounded-full bg-gray-100 text-gray-500">
            <svg class="h-7 w-7" fill="none" stroke="currentColor" viewBox="0 0 24 24" aria-hidden="true">
              <path stroke-linecap="round" stroke-linejoin="round" stroke-width="1.5" d="M16 11V7a4 4 0 00-8 0v4M5 9h14l1 12H4L5 9z"></path>
            </svg>
          </div>
          <h2 class="font-heading text-2xl font-semibold text-gray-900">
            ${isPaymentUnclear
              ? this.engine.t("checkout.paymentProcessing", "Payment Processing")
              : this.engine.t("checkout.emptyBasketTitle", "Your basket is empty")}
          </h2>
          <p class="mt-2 text-[0.9375rem] text-gray-600">
            ${isPaymentUnclear
              ? s.paymentError || this.engine.t("checkout.waitConfirmPayment", "Please wait while we confirm your payment...")
              : this.engine.t("checkout.emptyBasketMessage", "Add items to your basket before checking out.")}
          </p>
          <a href=${storeHomeUrl} class="mt-6 inline-flex checkout-button-primary px-6 py-3 text-[0.9375rem]">
            ${this.engine.t("checkout.returnToStore", "Return to store")}
          </a>
        </div>
      `;
    }

    // An edit made while a payment runs could not be part of that order
    const isLocked = this.engine.isPaying;
    const lockClass = `transition-opacity${isLocked ? " opacity-50" : ""}`;
    const showInterstitial = this.engine.showInterstitial;
    // Errors that belong to a section (shipping / payment selection) render inside that section,
    // next to the control that fixes them. Only unscoped errors use the banner at the top.
    const bannerError = showInterstitial || !this.engine.generalErrorScope ? s.generalError : "";
    const hasRecoveryWarnings = s.recoveryWarnings.length > 0;
    const pendingDiscountCode = this.engine.visiblePendingDiscountCode;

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
            <merchello-order-summary .engine=${this.engine} data-payment-lock ?inert=${isLocked} aria-busy=${isLocked ? "true" : "false"} class=${lockClass}></merchello-order-summary>
            ${this._renderSlot("summary-footer")}
          </div>
        </aside>

        <!-- Left Column: Delivery-First Checkout Flow -->
        <div class="order-last lg:order-first lg:col-span-7 pt-7 lg:pt-9 lg:pe-10 pb-12">
          <!-- Abandoned Cart Recovery Banner -->
          ${s.recoveryNotice || s.recoveryWarnings.length > 0
            ? html`
                <div
                  role="status"
                  class="mb-7 checkout-notice ${hasRecoveryWarnings ? "checkout-notice--warning" : "checkout-notice--info"}"
                >
                  ${hasRecoveryWarnings ? noticeIcons.warning : noticeIcons.info}
                  <div class="flex-1 min-w-0 space-y-1">
                    ${s.recoveryNotice ? html`<p class="font-medium">${s.recoveryNotice}</p>` : nothing}
                    ${hasRecoveryWarnings
                      ? html`
                          <ul class="list-disc ps-4 space-y-0.5 text-[0.8125rem]">
                            ${s.recoveryWarnings.map((warning) => html`<li>${warning}</li>`)}
                          </ul>
                        `
                      : nothing}
                  </div>
                  <button
                    type="button"
                    @click=${() => this.engine!.dismissRecoveryNotice()}
                    aria-label=${this.engine.t("checkout.dismissRecoveryNotice", "Dismiss recovery notice")}
                    class="flex-shrink-0 -m-2 p-2 rounded-md opacity-70 hover:opacity-100 focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-accent"
                  >
                    <svg class="w-4 h-4" fill="none" stroke="currentColor" viewBox="0 0 24 24" aria-hidden="true">
                      <path stroke-linecap="round" stroke-linejoin="round" stroke-width="2" d="M6 18L18 6M6 6l12 12"></path>
                    </svg>
                  </button>
                </div>
              `
            : nothing}

          <!-- Pending Shareable Discount Code Banner -->
          ${pendingDiscountCode
            ? html`
                <div role="status" class="mb-7 checkout-notice checkout-notice--info" data-testid="pending-discount-banner">
                  ${noticeIcons.info}
                  <div class="flex-1 min-w-0">
                    <p class="font-medium">
                      ${this.engine.t(
                        "checkout.pendingDiscountCodeNotice",
                        'Discount code "{0}" will apply automatically once eligibility requirements are met.',
                        pendingDiscountCode,
                      )}
                    </p>
                  </div>
                  <button
                    type="button"
                    @click=${() => this.engine!.dismissPendingDiscountNotice()}
                    aria-label=${this.engine.t("checkout.dismissPendingDiscountAria", "Dismiss discount code notice")}
                    class="flex-shrink-0 -m-2 p-2 rounded-md opacity-70 hover:opacity-100 focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-accent"
                  >
                    <svg class="w-4 h-4" fill="none" stroke="currentColor" viewBox="0 0 24 24" aria-hidden="true">
                      <path stroke-linecap="round" stroke-linejoin="round" stroke-width="2" d="M6 18L18 6M6 6l12 12"></path>
                    </svg>
                  </button>
                </div>
              `
            : nothing}

          <!-- General Error Banner (shown on both interstitial and checkout form) -->
          ${bannerError
            ? html`
                <div role="alert" tabindex="-1" data-checkout-error-anchor class="mb-7 checkout-notice checkout-notice--error">
                  ${noticeIcons.error}
                  <p class="font-medium">${bannerError}</p>
                </div>
              `
            : nothing}

          ${s.phase !== "submitting" && s.phase !== "redirecting" ? renderStopWaitingNotice(this.engine) : nothing}

          ${showInterstitial
            ? this._renderInterstitialUpsells(s.upsells.interstitial)
            : html`
                <!-- 1. Express Checkout (Apple Pay, Google Pay, PayPal, Link — hidden for zero-total or local pickup orders) -->
                ${!this.engine.isZeroTotalOrder && !this.engine.isLocalPickup && !this.engine.isPaymentGivenUp
                  ? html`<merchello-express-checkout .engine=${this.engine}></merchello-express-checkout>`
                  : nothing}

                <!-- Main Checkout Form -->
                <form @submit=${(e: Event) => this._onFormSubmit(e)} novalidate>
                  ${this._renderSlot("before-contact")}

                  <!-- 2. Contact & Account -->
                  <merchello-contact-section .engine=${this.engine} data-payment-lock ?inert=${isLocked} aria-busy=${isLocked ? "true" : "false"} class=${lockClass}></merchello-contact-section>

                  <!-- 3. Delivery (Ship vs Pick up in store when pickup locations exist) -->
                  ${s.requiresShipping
                    ? html`
                        <section
                          class="checkout-section ${lockClass}"
                          aria-labelledby="checkout-delivery-heading"
                          data-payment-lock
                          ?inert=${isLocked}
                          aria-busy=${isLocked ? "true" : "false"}
                        >
                          <div class="checkout-section-header">
                            <h2 id="checkout-delivery-heading" class="checkout-section-title">
                              ${this.engine.t("checkout.delivery", "Delivery")}
                            </h2>
                          </div>

                          ${s.hasPickupLocations || this.engine.isLocalPickup
                            ? html`
                                <div
                                  class="checkout-choice-cards mb-5"
                                  role="radiogroup"
                                  aria-label=${this.engine.t("checkout.deliveryMethod", "Delivery method")}
                                >
                                  <label class="checkout-choice-card ${!this.engine.isLocalPickup ? "checkout-choice-card--selected" : ""}">
                                    <input
                                      id="checkout-fulfillment-ship"
                                      type="radio"
                                      autocomplete="off"
                                      name="checkout-fulfillment-mode"
                                      value="ship"
                                      .checked=${!this.engine.isLocalPickup}
                                      ?disabled=${s.isUpdatingFulfillmentMode}
                                      @change=${() => void this.engine!.setFulfillmentMode("ship")}
                                    />
                                    <span class="checkout-choice-card-meta">
                                      <span class="checkout-choice-title">${this.engine.t("checkout.shipToAddress", "Ship")}</span>
                                    </span>
                                    <span class="checkout-choice-icon">
                                      <svg fill="none" stroke="currentColor" viewBox="0 0 24 24" aria-hidden="true">
                                        <path stroke-linecap="round" stroke-linejoin="round" stroke-width="1.5" d="M3 16.5v-9A1.5 1.5 0 014.5 6h9A1.5 1.5 0 0115 7.5V16.5m0 0h4.5a1.5 1.5 0 001.5-1.5v-3.172a1.5 1.5 0 00-.44-1.06l-2.328-2.329A1.5 1.5 0 0017.172 8H15m0 8.5a2 2 0 11-4 0m4 0H9m0 0a2 2 0 11-4 0m4 0H5"></path>
                                      </svg>
                                    </span>
                                  </label>
                                  <label class="checkout-choice-card ${this.engine.isLocalPickup ? "checkout-choice-card--selected" : ""}">
                                    <input
                                      id="checkout-fulfillment-pickup"
                                      type="radio"
                                      autocomplete="off"
                                      name="checkout-fulfillment-mode"
                                      value="pickup"
                                      .checked=${this.engine.isLocalPickup}
                                      ?disabled=${s.isUpdatingFulfillmentMode}
                                      @change=${() => void this.engine!.setFulfillmentMode("pickup")}
                                    />
                                    <span class="checkout-choice-card-meta">
                                      <span class="checkout-choice-title">${this.engine.t("checkout.pickUpInStore", "Pick up in store")}</span>
                                      <span class="checkout-choice-card-badge">${this.engine.t("checkout.free", "FREE")}</span>
                                    </span>
                                    <span class="checkout-choice-icon">
                                      <svg fill="none" stroke="currentColor" viewBox="0 0 24 24" aria-hidden="true">
                                        <path stroke-linecap="round" stroke-linejoin="round" stroke-width="1.5" d="M3 9.75L4.5 4.5h15L21 9.75M3 9.75v9.75A1.5 1.5 0 004.5 21h15a1.5 1.5 0 001.5-1.5V9.75M3 9.75h18M9 21v-6a1.5 1.5 0 011.5-1.5h3A1.5 1.5 0 0115 15v6"></path>
                                      </svg>
                                    </span>
                                  </label>
                                </div>
                              `
                            : nothing}

                          ${this.engine.isLocalPickup
                            ? this._renderPickupLocations(s.pickupLocations)
                            : html`
                                ${s.isLoggedIn && !this.engine.isGuestOnlyMode && shippableSavedAddresses.length > 0
                                  ? html`
                                      <div class="mb-3.5">
                                        ${renderSelectField({
                                          id: "checkout-saved-shipping-address",
                                          label: this.engine.t("checkout.useSavedAddress", "Use a saved address"),
                                          value: savedShippingAddressId,
                                          onChange: (e: Event) => {
                                            const selectEl = e.target as HTMLSelectElement;
                                            const val = selectEl.value;
                                            if (val) {
                                              void this.engine!.applySavedAddress("shipping", val);
                                            } else {
                                              selectEl.value = savedShippingAddressId;
                                            }
                                          },
                                          options: [
                                            html`<option value="">${this.engine.t("checkout.selectSavedAddress", "Select a saved address...")}</option>`,
                                            ...shippableSavedAddresses.map(
                                              (addr) => html`
                                                <option value=${addr.id} ?selected=${addr.id === savedShippingAddressId}>
                                                  ${addr.label || addr.name || addr.addressOne || this.engine!.t("checkout.savedAddress", "Saved address")} — ${[addr.addressOne, addr.townCity, addr.postalCode].filter(Boolean).join(", ")}
                                                </option>
                                              `,
                                            ),
                                          ],
                                        })}
                                      </div>
                                    `
                                  : nothing}
                                <merchello-address-form
                                  .engine=${this.engine}
                                  addressType="shipping"
                                  ?requirePhone=${s.billingSameAsShipping && s.isBillingPhoneRequired}
                                ></merchello-address-form>
                              `}
                        </section>
                      `
                    : html`<merchello-billing-section .engine=${this.engine} data-payment-lock ?inert=${isLocked} aria-busy=${isLocked ? "true" : "false"} class=${lockClass}></merchello-billing-section>`}

                  ${this._renderSlot("after-delivery")}

                  <!-- 4. Shipping Method (multi-warehouse + delivery date picker, or instant digital callout) -->
                  <merchello-shipping-section .engine=${this.engine} data-payment-lock ?inert=${isLocked} aria-busy=${isLocked ? "true" : "false"} class=${lockClass}></merchello-shipping-section>

                  ${this._renderSlot("after-shipping")}

                  <!-- 5. Billing Address: asked before payment, because the payment form is built from it -->
                  ${s.requiresShipping
                    ? html`<merchello-billing-section .engine=${this.engine} data-payment-lock ?inert=${isLocked} aria-busy=${isLocked ? "true" : "false"} class=${lockClass}></merchello-billing-section>`
                    : nothing}

                  <!-- 5.5. Optional Order Notes, Delivery Instructions & Gift Mode -->
                  <merchello-order-notes-section .engine=${this.engine} data-payment-lock ?inert=${isLocked} aria-busy=${isLocked ? "true" : "false"} class=${lockClass}></merchello-order-notes-section>

                  <!-- 6. Payment, Saved Methods, Order Bumps & Terms -->
                  <merchello-payment-section .engine=${this.engine}></merchello-payment-section>

                  ${this._renderSlot("after-payment")}
                </form>
              `}
        </div>
      </div>

      <!-- Modals -->
      <merchello-terms-modal .engine=${this.engine}></merchello-terms-modal>
      <merchello-forgot-password-modal .engine=${this.engine}></merchello-forgot-password-modal>
    `;
  }

  private _renderPickupLocations(locations: CheckoutShippingOptionDto[]): TemplateResult {
    const s = this.engine!.state;
    const selectedId = s.selectedPickupWarehouseId;
    const pickupErrors = s.basket.errors.filter((e) => e.isShippingError || e.isStockError);
    // With pickup the shipping section is not there, so what it would say after Pay is said here
    const blockingError = s.shippingError || (this.engine!.generalErrorScope === "shipping" ? s.generalError : "");

    return html`
      <div class="space-y-3" data-pickup-locations>
        <div class="flex items-center justify-between gap-2">
          <h3 class="text-sm font-semibold text-gray-900">
            ${this.engine!.t("checkout.pickupLocation", "Pickup location")}
          </h3>
          ${s.isUpdatingFulfillmentMode
            ? html`<span class="text-xs text-gray-500">${this.engine!.t("checkout.updating", "Updating...")}</span>`
            : nothing}
        </div>

        ${blockingError
          ? html`
              <div role="alert" data-checkout-error-anchor tabindex="-1" class="checkout-notice checkout-notice--error">
                ${noticeIcons.error}
                <p class="font-medium">${blockingError}</p>
              </div>
            `
          : nothing}

        ${pickupErrors.length > 0
          ? html`
              <div role="alert" data-checkout-error-anchor tabindex="-1" class="checkout-notice checkout-notice--warning">
                ${noticeIcons.warning}
                <ul class="list-disc ps-4 space-y-0.5 text-[0.8125rem]">
                  ${pickupErrors.map((err) => html`<li>${err.message}</li>`)}
                </ul>
              </div>
            `
          : nothing}

        <div class="checkout-choice-group" role="radiogroup" aria-label=${this.engine!.t("checkout.pickupLocation", "Pickup location")}>
          ${locations.map((loc) => {
            const warehouseId = loc.pickupWarehouseId ?? "";
            const isAvailable = loc.isAvailable !== false;
            const isSelected = Boolean(warehouseId && selectedId === warehouseId && isAvailable);
            const openHours = this._formatPickupHours(loc.pickupOperatingHours);

            return html`
              <label
                class="checkout-choice ${isSelected ? "checkout-choice--selected" : ""} ${!isAvailable ? "checkout-choice--disabled" : ""}"
                data-pickup-location=${warehouseId}
              >
                <input
                  type="radio"
                  autocomplete="off"
                  name="checkout-pickup-location"
                  value=${warehouseId}
                  .checked=${isSelected}
                  ?disabled=${!isAvailable || s.isUpdatingFulfillmentMode}
                  @change=${() => void this.engine!.selectPickupLocation(warehouseId)}
                />
                <div class="flex-1 min-w-0">
                  <div class="flex flex-wrap items-center gap-x-2 gap-y-1">
                    <span class="checkout-choice-title">${loc.name}</span>
                  </div>
                  ${loc.pickupAddressSummary
                    ? html`<p class="checkout-choice-description">${loc.pickupAddressSummary}</p>`
                    : nothing}
                  ${isAvailable && loc.expectedReadyTimeLabel
                    ? html`<p class="checkout-choice-description font-medium !text-gray-700">${loc.expectedReadyTimeLabel}</p>`
                    : nothing}
                  ${isAvailable && loc.hasBackorderedItems
                    ? html`<p class="checkout-choice-description font-medium !text-amber-700">
                        ${this.engine!.t("checkout.pickupBackorderNotice", "Some items are on backorder — ready time may be longer")}
                      </p>`
                    : nothing}
                  ${!isAvailable && loc.unavailableReason
                    ? html`<p class="checkout-choice-description !text-error">${loc.unavailableReason}</p>`
                    : nothing}
                  ${isSelected && loc.pickupInstructions
                    ? html`<p class="checkout-choice-description !mt-2">${loc.pickupInstructions}</p>`
                    : nothing}
                  ${isSelected && openHours.length > 0
                    ? html`
                        <div class="checkout-choice-description !mt-2 space-y-0.5">
                          ${openHours.map((line) => html`<div>${line}</div>`)}
                        </div>
                      `
                    : nothing}
                </div>
                <span class="checkout-choice-price ${isAvailable ? "checkout-text-success" : ""}">
                  ${isAvailable
                    ? this.engine!.t("checkout.free", "FREE")
                    : this.engine!.t("checkout.pickupUnavailable", "Out of stock")}
                </span>
              </label>
            `;
          })}
        </div>

        <p class="text-[0.8125rem] text-gray-600">
          ${this.engine!.t("checkout.pickupWaitForEmail", "We'll send you an email as soon as your order is ready for pickup.")}
        </p>
      </div>
    `;
  }

  private _formatPickupHours(hours?: WarehousePickupHoursEntryDto[] | null): string[] {
    if (!hours || hours.length === 0) return [];
    const locale = this.engine?.state.culture || undefined;
    let formatter: Intl.DateTimeFormat | null = null;
    try {
      formatter = new Intl.DateTimeFormat(locale, { weekday: "short", timeZone: "UTC" });
    } catch {
      formatter = null;
    }

    const fallbackDays = ["Sun", "Mon", "Tue", "Wed", "Thu", "Fri", "Sat"];
    const formatDay = (dayOfWeek: number): string => {
      if (formatter && dayOfWeek >= 0 && dayOfWeek <= 6) {
        // 2024-01-07 is a Sunday (UTC); offset by dayOfWeek gives exact weekday name in locale.
        return formatter.format(new Date(Date.UTC(2024, 0, 7 + dayOfWeek)));
      }
      return fallbackDays[dayOfWeek] ?? "";
    };

    const ordered = hours
      .filter((h) => h.isOpen && h.openTime && h.closeTime)
      .sort((a, b) => {
        const rankA = a.dayOfWeek === 0 ? 7 : a.dayOfWeek;
        const rankB = b.dayOfWeek === 0 ? 7 : b.dayOfWeek;
        return rankA - rankB;
      });

    const lines: string[] = [];
    let idx = 0;
    while (idx < ordered.length) {
      const start = ordered[idx];
      const range = `${start.openTime}–${start.closeTime}`;
      let endIdx = idx;
      while (endIdx + 1 < ordered.length) {
        const prev = ordered[endIdx];
        const next = ordered[endIdx + 1];
        const prevRank = prev.dayOfWeek === 0 ? 7 : prev.dayOfWeek;
        const nextRank = next.dayOfWeek === 0 ? 7 : next.dayOfWeek;
        if (nextRank === prevRank + 1 && `${next.openTime}–${next.closeTime}` === range) {
          endIdx++;
        } else {
          break;
        }
      }

      const startLabel = formatDay(start.dayOfWeek);
      const endLabel = formatDay(ordered[endIdx].dayOfWeek);
      lines.push(endIdx > idx ? `${startLabel}–${endLabel}: ${range}` : `${startLabel}: ${range}`);
      idx = endIdx + 1;
    }
    return lines;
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
        <!-- Offers can run long on a phone, so the way past them is always in view first. -->
        <div class="flex justify-end -mb-4">
          <button type="button" class="checkout-link text-sm py-2" @click=${() => this.engine!.dismissInterstitial()}>
            ${this.engine!.t("checkout.continueToCheckout", "Continue to checkout")}
          </button>
        </div>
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
                <h2 class="checkout-section-title" style=${headingStyle || nothing}>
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
                            class="rounded-xl border border-gray-200 bg-surface p-4 flex flex-col gap-3"
                            style=${cardStyle || nothing}
                          >
                            ${product.imageUrl
                              ? html`
                                  <div class="w-full h-40 rounded-lg overflow-hidden bg-gray-100">
                                    <img src=${product.imageUrl} alt=${product.name} loading="lazy" class="w-full h-full object-cover" />
                                  </div>
                                `
                              : nothing}
                            <div class="flex-1">
                              <h3 class="text-[0.9375rem] font-semibold text-gray-900" style=${nameStyle || nothing}>${product.name}</h3>
                              <div class="flex items-baseline gap-2 mt-1">
                                <span class="text-base font-semibold text-gray-900" style=${priceStyle || nothing}>${displayPrice}</span>
                                ${showPreviousPrice
                                  ? html`<span class="text-[0.8125rem] text-gray-500 line-through">${product.formattedPreviousPrice}</span>`
                                  : nothing}
                              </div>
                              ${product.hasVariants && product.variants && product.variants.length > 0
                                ? html`
                                    <div class="checkout-select mt-2.5">
                                    <select
                                      aria-label=${this.engine!.t("checkout.selectOptionFor", "Select option for {0}", product.name)}
                                      class="checkout-input-compact"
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
                                    ${selectChevronIcon}
                                    </div>
                                  `
                                : nothing}
                            </div>
                            <button
                              type="button"
                              ?disabled=${!canAdd || isAdding}
                              @click=${() => void this.engine!.addUpsellProduct(product, suggestion.upsellRuleId)}
                              style=${!isAdded && buttonStyle ? buttonStyle : nothing}
                              class="w-full checkout-button-primary py-3 text-[0.9375rem]"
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

        <div class="pt-5 border-t border-gray-200">
          <button
            type="button"
            @click=${() => this.engine!.dismissInterstitial()}
            style=${firstSecondaryStyle || nothing}
            class="w-full checkout-button-secondary py-3.5 text-base"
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
