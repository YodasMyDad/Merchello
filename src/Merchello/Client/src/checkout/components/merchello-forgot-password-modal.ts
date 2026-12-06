import { html, nothing, type TemplateResult } from "lit";
import { customElement, property } from "lit/decorators.js";
import type { CheckoutEngine } from "../engine/checkout-engine.js";
import { LightDomElement } from "./light-dom-element.js";

@customElement("merchello-forgot-password-modal")
export class MerchelloForgotPasswordModalElement extends LightDomElement {
  @property({ attribute: false })
  public engine!: CheckoutEngine;

  private readonly _onKeyDown = (event: KeyboardEvent): void => {
    if (event.key === "Escape" && this.engine?.state.isForgotPasswordModalOpen) {
      this.engine.closeForgotPasswordModal();
    }
  };

  public override connectedCallback(): void {
    super.connectedCallback();
    window.addEventListener("keydown", this._onKeyDown);
  }

  public override disconnectedCallback(): void {
    super.disconnectedCallback();
    window.removeEventListener("keydown", this._onKeyDown);
  }

  protected override render(): TemplateResult | typeof nothing {
    if (!this.engine || !this.engine.state.isForgotPasswordModalOpen) {
      return nothing;
    }

    const s = this.engine.state;
    return html`
      <div
        class="fixed inset-0 z-50 flex items-center justify-center bg-black/50 p-4"
        role="dialog"
        aria-modal="true"
        aria-labelledby="forgot-password-title"
        @click=${(e: MouseEvent) => {
          if (e.target === e.currentTarget) {
            this.engine.closeForgotPasswordModal();
          }
        }}
      >
        <div class="relative bg-white rounded-xl p-6 max-w-sm w-full shadow-2xl">
          <button
            type="button"
            @click=${() => this.engine.closeForgotPasswordModal()}
            class="absolute top-3 right-3 checkout-icon-button text-gray-400 hover:text-gray-700"
            aria-label="Close"
          >
            <svg class="w-5 h-5" fill="none" stroke="currentColor" viewBox="0 0 24 24">
              <path stroke-linecap="round" stroke-linejoin="round" stroke-width="2" d="M6 18L18 6M6 6l12 12"></path>
            </svg>
          </button>

          <h3 id="forgot-password-title" class="font-heading text-lg font-semibold text-gray-900 mb-3">
            Reset Password
          </h3>

          ${s.isForgotPasswordLoading
            ? html`
                <div class="text-center py-6" role="status">
                  <svg class="animate-spin h-8 w-8 mx-auto text-accent" viewBox="0 0 24 24">
                    <circle class="opacity-25" cx="12" cy="12" r="10" stroke="currentColor" stroke-width="4" fill="none"></circle>
                    <path class="opacity-75" fill="currentColor" d="M4 12a8 8 0 018-8V0C5.373 0 0 5.373 0 12h4z"></path>
                  </svg>
                  <p class="text-sm text-gray-600 mt-3">Sending reset link...</p>
                </div>
              `
            : s.isForgotPasswordSuccess
              ? html`
                  <div class="text-center py-3">
                    <div class="w-12 h-12 mx-auto mb-3 bg-green-100 rounded-full flex items-center justify-center">
                      <svg class="w-6 h-6 text-green-600" fill="none" stroke="currentColor" viewBox="0 0 24 24">
                        <path stroke-linecap="round" stroke-linejoin="round" stroke-width="2" d="M5 13l4 4L19 7"></path>
                      </svg>
                    </div>
                    <p class="text-sm font-medium text-gray-900">Check your email</p>
                    <p class="text-xs text-gray-600 mt-1 mb-4">
                      If an account exists for <strong class="font-medium">${s.email}</strong>, a password reset link is on its way.
                    </p>
                    <button
                      type="button"
                      @click=${() => this.engine.closeForgotPasswordModal()}
                      class="checkout-button-secondary text-sm py-2 px-5"
                    >
                      Close
                    </button>
                  </div>
                `
              : html`
                  <p class="text-sm text-gray-600 mb-4">
                    We'll send a password reset link to your email address.
                  </p>
                  <div class="mb-4">
                    <label for="forgot-password-email" class="checkout-label-compact">Email</label>
                    <input
                      id="forgot-password-email"
                      type="email"
                      .value=${s.email}
                      disabled
                      class="checkout-input-compact bg-gray-50 cursor-not-allowed"
                    />
                  </div>
                  ${s.forgotPasswordError
                    ? html`<p role="alert" class="text-xs text-red-600 mb-3">${s.forgotPasswordError}</p>`
                    : nothing}
                  <div class="flex gap-2.5">
                    <button
                      type="button"
                      @click=${() => this.engine.closeForgotPasswordModal()}
                      class="flex-1 checkout-button-secondary text-sm py-2 px-4"
                    >
                      Cancel
                    </button>
                    <button
                      type="button"
                      @click=${() => void this.engine.sendForgotPasswordEmail()}
                      class="flex-1 checkout-button-primary text-sm py-2 px-4"
                    >
                      Send reset link
                    </button>
                  </div>
                `}
        </div>
      </div>
    `;
  }
}

declare global {
  interface HTMLElementTagNameMap {
    "merchello-forgot-password-modal": MerchelloForgotPasswordModalElement;
  }
}
