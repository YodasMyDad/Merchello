import { html, type TemplateResult } from "lit";
import { customElement, state } from "lit/decorators.js";
import { checkoutApi, resolveCheckoutBaseUrl, resolveStoreHomeUrl } from "../api/checkout-api.js";
import { safeRedirect } from "../utils/security.js";
import { LightDomElement } from "./light-dom-element.js";

type ReturnStatus = "checking" | "success" | "pending" | "error";

@customElement("merchello-payment-return")
export class MerchelloPaymentReturnElement extends LightDomElement {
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

  public override connectedCallback(): void {
    super.connectedCallback();
    void this._checkPaymentStatus();
  }

  public override disconnectedCallback(): void {
    super.disconnectedCallback();
    if (this._retryTimer !== null) window.clearTimeout(this._retryTimer);
    if (this._redirectTimer !== null) window.clearTimeout(this._redirectTimer);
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
      this._message = result.message || "";

      if (result.success && result.paymentId) {
        if (result.invoiceId) {
          this._status = "success";
          const target = result.redirectUrl || `${resolveCheckoutBaseUrl()}/confirmation/${result.invoiceId}`;
          this._redirectTimer = window.setTimeout(() => {
            safeRedirect(target);
          }, 1200);
        } else {
          this._status = "error";
          this._message = this._message || "Unable to locate your order confirmation. Please contact support.";
        }
      } else if (result.success) {
        this._status = "pending";
        this._retryCount++;
        if (this._retryCount < this._maxRetries) {
          this._retryTimer = window.setTimeout(() => {
            this._retryTimer = null;
            void this._checkPaymentStatus();
          }, 3000);
        }
      } else {
        this._status = "error";
        this._message = this._message || "We could not confirm your payment.";
      }
    } catch {
      this._status = "error";
      this._message = "An error occurred while checking your payment status.";
    } finally {
      this._isChecking = false;
    }
  }

  protected override render(): TemplateResult {
    return html`
      <div class="max-w-lg mx-auto text-center py-12">
        ${this._status === "checking" || (this._isChecking && this._status !== "pending")
          ? html`
              <div class="space-y-4" role="status">
                <div class="mx-auto w-16 h-16 flex items-center justify-center">
                  <svg class="animate-spin h-12 w-12 text-accent" viewBox="0 0 24 24">
                    <circle class="opacity-25" cx="12" cy="12" r="10" stroke="currentColor" stroke-width="4" fill="none"></circle>
                    <path class="opacity-75" fill="currentColor" d="M4 12a8 8 0 018-8V0C5.373 0 0 5.373 0 12h4z"></path>
                  </svg>
                </div>
                <h1 class="font-heading text-2xl font-semibold text-gray-900">Processing Your Payment</h1>
                <p class="text-gray-600">Please wait while we confirm your payment...</p>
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
                  <h1 class="font-heading text-2xl font-semibold text-gray-900">Payment Successful</h1>
                  <p class="text-gray-600">Redirecting to your order confirmation...</p>
                </div>
              `
            : this._status === "pending"
              ? html`
                  <div class="space-y-4" role="status">
                    <div class="mx-auto w-16 h-16 bg-amber-100 rounded-full flex items-center justify-center">
                      <svg class="w-8 h-8 text-amber-600" fill="none" stroke="currentColor" viewBox="0 0 24 24">
                        <path stroke-linecap="round" stroke-linejoin="round" stroke-width="2" d="M12 8v4l3 3m6-3a9 9 0 11-18 0 9 9 0 0118 0z"></path>
                      </svg>
                    </div>
                    <h1 class="font-heading text-2xl font-semibold text-gray-900">Payment Processing</h1>
                    ${this._message ? html`<p class="text-gray-600">${this._message}</p>` : ""}
                    <p class="text-sm text-gray-500">This may take a few moments. Please don't close this page.</p>
                    <div class="pt-4">
                      <button
                        type="button"
                        @click=${() => void this._checkPaymentStatus()}
                        ?disabled=${this._isChecking}
                        class="checkout-button-primary px-6 py-2.5 text-sm"
                      >
                        ${this._isChecking ? "Checking..." : "Check status"}
                      </button>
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
                    <h1 class="font-heading text-2xl font-semibold text-gray-900">Payment Failed</h1>
                    <p class="text-gray-600">${this._message}</p>
                    <div class="pt-4 flex flex-wrap items-center justify-center gap-3">
                      <a href="${resolveCheckoutBaseUrl()}/payment" class="checkout-button-primary px-6 py-2.5 text-sm">
                        Try again
                      </a>
                      <a href="${resolveStoreHomeUrl()}" class="checkout-button-secondary px-6 py-2.5 text-sm">
                        Return to store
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
