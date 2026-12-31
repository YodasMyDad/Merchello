import { html, type TemplateResult } from "lit";
import { customElement, property, state } from "lit/decorators.js";
import {
  checkoutApi,
  resolveCheckoutBaseUrl,
  resolveCheckoutRedirectUrl,
  resolveStoreHomeUrl,
} from "../api/checkout-api.js";
import { safeRedirect } from "../utils/security.js";
import { LightDomElement } from "./light-dom-element.js";

type ReturnStatus = "checking" | "success" | "pending" | "timed_out" | "thanks" | "not_shown" | "error";

@customElement("merchello-payment-return")
export class MerchelloPaymentReturnElement extends LightDomElement {
  @property({ type: String, attribute: "data-script-id" })
  public dataScriptId = "";

  @property({ attribute: false })
  public strings: Record<string, string> = {};

  @state()
  private _status: ReturnStatus = "checking";

  @state()
  private _isChecking = false;

  @state()
  private _message = "";

  private _retryCount = 0;
  private readonly _maxRetries = 10;
  private _retryTimer: number | null = null;
  private _redirectTimer: number | null = null;

  private readonly _handlePageShow = (event: PageTransitionEvent): void => {
    if (event.persisted) {
      this._retryCount = 0;
      void this._checkPaymentStatus();
    }
  };

  public override connectedCallback(): void {
    super.connectedCallback();
    if (Object.keys(this.strings).length === 0 && this.dataScriptId) {
      const scriptEl = document.getElementById(this.dataScriptId);
      if (scriptEl?.textContent) {
        try {
          const parsed = JSON.parse(scriptEl.textContent) as Record<string, string>;
          if (parsed && typeof parsed === "object" && !Array.isArray(parsed)) {
            this.strings = parsed;
          }
        } catch {
          // Fallback cleanly to English defaults
        }
      }
    }
    window.removeEventListener("pageshow", this._handlePageShow);
    window.addEventListener("pageshow", this._handlePageShow);
    void this._checkPaymentStatus();
  }

  private _t(key: string, fallback: string): string {
    const val = this.strings?.[key];
    return typeof val === "string" && val.trim().length > 0 ? val : fallback;
  }

  public override disconnectedCallback(): void {
    super.disconnectedCallback();
    window.removeEventListener("pageshow", this._handlePageShow);
    if (this._retryTimer !== null) window.clearTimeout(this._retryTimer);
    if (this._redirectTimer !== null) window.clearTimeout(this._redirectTimer);
  }

  private _onManualRetry(): void {
    this._retryCount = 0;
    this._status = "checking";
    void this._checkPaymentStatus();
  }

  private async _checkPaymentStatus(): Promise<void> {
    if (this._isChecking) return;

    if (this._retryTimer !== null) {
      window.clearTimeout(this._retryTimer);
      this._retryTimer = null;
    }

    this._isChecking = true;
    try {
      const result = await checkoutApi.checkPaymentReturn(window.location.search);
      if (!result.success && result.isAmbiguousFailure) {
        this._onStatusCheckFailed();
        return;
      }

      this._message = result.message || "";

      if (result.isUnknownVisitor) {
        this._status = result.success ? "thanks" : "not_shown";
        return;
      }

      if (result.success && result.paymentId) {
        if (result.invoiceId) {
          this._status = "success";
          const target = resolveCheckoutRedirectUrl(
            result.redirectUrl,
            `${resolveCheckoutBaseUrl()}/confirmation/${result.invoiceId}`,
          );
          this._redirectTimer = window.setTimeout(() => {
            safeRedirect(target);
          }, 1200);
        } else {
          this._status = "error";
          this._message =
            this._message ||
            this._t("checkout.unableLocateConfirmation", "Unable to locate your order confirmation. Please contact support.");
        }
      } else if (result.success) {
        this._awaitConfirmation();
      } else {
        this._status = "error";
        this._message = this._message || this._t("checkout.couldNotConfirmPayment", "We could not confirm your payment.");
      }
    } catch {
      this._onStatusCheckFailed();
    } finally {
      this._isChecking = false;
    }
  }

  // A failed check says nothing about the payment itself, so keep waiting rather than invite a second payment
  private _onStatusCheckFailed(): void {
    this._message = this._t(
      "checkout.paymentStatusCheckError",
      "An error occurred while checking your payment status.",
    );
    this._awaitConfirmation();
  }

  private _awaitConfirmation(): void {
    this._retryCount++;
    if (this._retryCount < this._maxRetries) {
      this._status = "pending";
      this._retryTimer = window.setTimeout(() => {
        this._retryTimer = null;
        void this._checkPaymentStatus();
      }, 3000);
      return;
    }

    this._status = "timed_out";
    this._message =
      this._message ||
      this._t(
        "checkout.paymentStillConfirming",
        "Your payment is still being confirmed by the payment provider. You can check again or watch for your confirmation email.",
      );
  }

  // The order belongs to another browser: a payment link opened on a phone, or a banking app that opens its own browser.
  // The payment may have gone through, so this neither calls it failed nor offers to pay again.
  private _renderUnknownVisitor(): TemplateResult {
    const isThanked = this._status === "thanks";
    return html`
      <div class="space-y-4" role="status">
        <div class="mx-auto w-16 h-16 bg-gray-100 rounded-full flex items-center justify-center">
          <svg class="w-8 h-8 text-gray-600" fill="none" stroke="currentColor" viewBox="0 0 24 24" aria-hidden="true">
            <path stroke-linecap="round" stroke-linejoin="round" stroke-width="2" d="M13 16h-1v-4h-1m1-4h.01M21 12a9 9 0 11-18 0 9 9 0 0118 0z"></path>
          </svg>
        </div>
        <h1 class="font-heading text-2xl font-semibold text-gray-900">
          ${isThanked
            ? this._t("checkout.linkPaymentThanks", "Thank you")
            : this._t("checkout.orderNotShown", "We can't show your order here")}
        </h1>
        <p class="text-gray-600">
          ${isThanked
            ? this._t("checkout.linkPaymentThanksText", "Your payment is being confirmed. You don't need to pay again.")
            : this._t(
                "checkout.orderNotShownText",
                "This browser was not used to place the order. If you have paid, you don't need to pay again: check your email for the order confirmation.",
              )}
        </p>
        <div class="pt-4">
          <a href="${resolveStoreHomeUrl()}" class="checkout-button-secondary">
            ${this._t("checkout.returnToStore", "Return to store")}
          </a>
        </div>
      </div>
    `;
  }

  protected override render(): TemplateResult {
    if (this._status === "thanks" || this._status === "not_shown") {
      return html`<div class="w-full max-w-lg mx-auto text-center py-12">${this._renderUnknownVisitor()}</div>`;
    }

    return html`
      <div class="w-full max-w-lg mx-auto text-center py-12">
        ${this._status === "checking" || (this._isChecking && this._status !== "pending")
          ? html`
              <div class="space-y-4" role="status">
                <div class="mx-auto w-16 h-16 flex items-center justify-center">
                  <svg class="animate-spin h-12 w-12 text-accent" viewBox="0 0 24 24" aria-hidden="true">
                    <circle class="opacity-25" cx="12" cy="12" r="10" stroke="currentColor" stroke-width="4" fill="none"></circle>
                    <path class="opacity-75" fill="currentColor" d="M4 12a8 8 0 018-8V0C5.373 0 0 5.373 0 12h4z"></path>
                  </svg>
                </div>
                <h1 class="font-heading text-2xl font-semibold text-gray-900">
                  ${this._t("checkout.processingYourPayment", "Processing Your Payment")}
                </h1>
                <p class="text-gray-600">
                  ${this._t("checkout.waitConfirmPayment", "Please wait while we confirm your payment...")}
                </p>
              </div>
            `
          : this._status === "success"
            ? html`
                <div class="space-y-4" role="status">
                  <div class="mx-auto w-16 h-16 bg-green-100 rounded-full flex items-center justify-center">
                    <svg class="w-8 h-8 text-green-600" fill="none" stroke="currentColor" viewBox="0 0 24 24">
                      <path stroke-linecap="round" stroke-linejoin="round" stroke-width="2" d="M5 13l4 4L19 7"></path>
                    </svg>
                  </div>
                  <h1 class="font-heading text-2xl font-semibold text-gray-900">
                    ${this._t("checkout.paymentSuccessful", "Payment successful")}
                  </h1>
                  <p class="text-gray-600">
                    ${this._t("checkout.redirectingToConfirmation", "Redirecting to your order confirmation...")}
                  </p>
                </div>
              `
            : this._status === "pending" || this._status === "timed_out"
              ? html`
                  <div class="space-y-4" role="status">
                    <div class="mx-auto w-16 h-16 bg-amber-100 rounded-full flex items-center justify-center">
                      <svg class="w-8 h-8 text-amber-600" fill="none" stroke="currentColor" viewBox="0 0 24 24">
                        <path stroke-linecap="round" stroke-linejoin="round" stroke-width="2" d="M12 8v4l3 3m6-3a9 9 0 11-18 0 9 9 0 0118 0z"></path>
                      </svg>
                    </div>
                    <h1 class="font-heading text-2xl font-semibold text-gray-900">
                      ${this._status === "timed_out"
                        ? this._t("checkout.paymentConfirmationDelayed", "Payment Confirmation Delayed")
                        : this._t("checkout.paymentProcessing", "Payment Processing")}
                    </h1>
                    ${this._message ? html`<p class="text-gray-600">${this._message}</p>` : ""}
                    <p class="text-sm text-gray-500">
                      ${this._status === "timed_out"
                        ? this._t(
                            "checkout.paymentDelayedHint",
                            "No need to pay again — click below to check status or check your email for order confirmation.",
                          )
                        : this._t(
                            "checkout.paymentProcessingHint",
                            "This may take a few moments. Please don't close this page.",
                          )}
                    </p>
                    <div class="pt-4 flex flex-col-reverse sm:flex-row sm:flex-wrap items-stretch sm:items-center justify-center gap-3">
                      <button
                        type="button"
                        @click=${() => this._onManualRetry()}
                        ?disabled=${this._isChecking}
                        class="checkout-button-primary"
                      >
                        ${this._isChecking
                          ? this._t("checkout.checking", "Checking...")
                          : this._t("checkout.checkStatus", "Check status")}
                      </button>
                      ${this._status === "timed_out"
                        ? html`<a href="${resolveStoreHomeUrl()}" class="checkout-button-secondary">${this._t("checkout.returnToStore", "Return to store")}</a>`
                        : ""}
                    </div>
                  </div>
                `
              : html`
                  <div class="space-y-4" role="alert">
                    <div class="mx-auto w-16 h-16 bg-red-100 rounded-full flex items-center justify-center">
                      <svg class="w-8 h-8 text-red-600" fill="none" stroke="currentColor" viewBox="0 0 24 24">
                        <path stroke-linecap="round" stroke-linejoin="round" stroke-width="2" d="M6 18L18 6M6 6l12 12"></path>
                      </svg>
                    </div>
                    <h1 class="font-heading text-2xl font-semibold text-gray-900">
                      ${this._t("checkout.paymentFailed", "Payment Failed")}
                    </h1>
                    <p class="text-gray-600">${this._message}</p>
                    <div class="pt-4 flex flex-col-reverse sm:flex-row sm:flex-wrap items-stretch sm:items-center justify-center gap-3">
                      <a href="${resolveCheckoutBaseUrl()}/payment" class="checkout-button-primary">
                        ${this._t("checkout.tryAgain", "Try again")}
                      </a>
                      <a href="${resolveStoreHomeUrl()}" class="checkout-button-secondary">
                        ${this._t("checkout.returnToStore", "Return to store")}
                      </a>
                    </div>
                  </div>
                `}
      </div>
    `;
  }
}

declare global {
  interface HTMLElementTagNameMap {
    "merchello-payment-return": MerchelloPaymentReturnElement;
  }
}
