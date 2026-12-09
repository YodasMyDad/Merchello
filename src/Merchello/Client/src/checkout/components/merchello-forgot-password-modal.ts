import { html, nothing, type PropertyValues, type TemplateResult } from "lit";
import { customElement, property } from "lit/decorators.js";
import type { CheckoutEngine } from "../engine/checkout-engine.js";
import { LightDomElement } from "./light-dom-element.js";

const FOCUSABLE_SELECTOR =
  'a[href], button:not([disabled]), input:not([disabled]), select:not([disabled]), textarea:not([disabled]), [tabindex]:not([tabindex="-1"])';

@customElement("merchello-forgot-password-modal")
export class MerchelloForgotPasswordModalElement extends LightDomElement {
  @property({ attribute: false })
  public engine!: CheckoutEngine;

  private _wasOpen = false;
  private _previousFocus: HTMLElement | null = null;

  private readonly _onKeyDown = (event: KeyboardEvent): void => {
    if (!this.engine?.state.isForgotPasswordModalOpen) {
      return;
    }

    if (event.key === "Escape") {
      event.preventDefault();
      this.engine.closeForgotPasswordModal();
      return;
    }

    if (event.key === "Tab") {
      this._trapFocus(event);
    }
  };

  public override connectedCallback(): void {
    super.connectedCallback();
    window.addEventListener("keydown", this._onKeyDown);
  }

  public override disconnectedCallback(): void {
    super.disconnectedCallback();
    window.removeEventListener("keydown", this._onKeyDown);
    if (this._wasOpen) {
      document.body.style.overflow = "";
      this._wasOpen = false;
    }
  }

  protected override updated(_changed: PropertyValues): void {
    const isOpen = Boolean(this.engine?.state.isForgotPasswordModalOpen);
    if (isOpen && !this._wasOpen) {
      this._wasOpen = true;
      this._previousFocus =
        document.activeElement instanceof HTMLElement ? document.activeElement : null;
      document.body.style.overflow = "hidden";
      const dialog = this.querySelector<HTMLElement>('[role="dialog"]');
      const focusable = dialog?.querySelector<HTMLElement>(FOCUSABLE_SELECTOR);
      focusable?.focus();
    } else if (!isOpen && this._wasOpen) {
      this._wasOpen = false;
      document.body.style.overflow = "";
      if (this._previousFocus && this._previousFocus.isConnected) {
        this._previousFocus.focus();
      }
      this._previousFocus = null;
    }
  }

  private _trapFocus(event: KeyboardEvent): void {
    const dialog = this.querySelector<HTMLElement>('[role="dialog"]');
    if (!dialog) return;
    const focusables = Array.from(dialog.querySelectorAll<HTMLElement>(FOCUSABLE_SELECTOR)).filter(
      (el) => el.offsetParent !== null || el === document.activeElement,
    );
    if (focusables.length === 0) return;
    const first = focusables[0];
    const last = focusables[focusables.length - 1];
    if (event.shiftKey) {
      if (document.activeElement === first || !dialog.contains(document.activeElement)) {
        event.preventDefault();
        last.focus();
      }
    } else if (document.activeElement === last || !dialog.contains(document.activeElement)) {
      event.preventDefault();
      first.focus();
    }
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
        <div
          class="relative rounded-xl p-6 max-w-sm w-full shadow-2xl"
          style="background-color: var(--checkout-surface, #ffffff); color: var(--checkout-text, #111827);"
        >
          <button
            type="button"
            @click=${() => this.engine.closeForgotPasswordModal()}
            class="absolute top-3 right-3 checkout-icon-button text-gray-400 hover:text-gray-700"
            aria-label=${this.engine.t("checkout.close", "Close")}
          >
            <svg class="w-5 h-5" fill="none" stroke="currentColor" viewBox="0 0 24 24" aria-hidden="true">
              <path stroke-linecap="round" stroke-linejoin="round" stroke-width="2" d="M6 18L18 6M6 6l12 12"></path>
            </svg>
          </button>

          <h3 id="forgot-password-title" class="font-heading text-lg font-semibold mb-3">
            ${this.engine.t("checkout.resetPassword", "Reset Password")}
          </h3>

          ${s.isForgotPasswordLoading
            ? html`
                <div class="text-center py-6" role="status">
                  <svg class="animate-spin h-8 w-8 mx-auto text-accent" viewBox="0 0 24 24" aria-hidden="true">
                    <circle class="opacity-25" cx="12" cy="12" r="10" stroke="currentColor" stroke-width="4" fill="none"></circle>
                    <path class="opacity-75" fill="currentColor" d="M4 12a8 8 0 018-8V0C5.373 0 0 5.373 0 12h4z"></path>
                  </svg>
                  <p class="text-sm text-gray-600 mt-3">${this.engine.t("checkout.sendingResetLink", "Sending reset link...")}</p>
                </div>
              `
            : s.isForgotPasswordSuccess
              ? html`
                  <div class="text-center py-3">
                    <div class="w-12 h-12 mx-auto mb-3 bg-green-100 rounded-full flex items-center justify-center">
                      <svg class="w-6 h-6 text-green-600" fill="none" stroke="currentColor" viewBox="0 0 24 24" aria-hidden="true">
                        <path stroke-linecap="round" stroke-linejoin="round" stroke-width="2" d="M5 13l4 4L19 7"></path>
                      </svg>
                    </div>
                    <p class="text-sm font-medium">${this.engine.t("checkout.checkYourEmail", "Check your email")}</p>
                    <p class="text-xs text-gray-600 mt-1 mb-4">
                      ${this.engine.t("checkout.resetLinkSentPrefix", "If an account exists for")}
                      <strong class="font-medium">${s.email}</strong>,
                      ${this.engine.t("checkout.resetLinkSentSuffix", "a password reset link is on its way.")}
                    </p>
                    <button
                      type="button"
                      @click=${() => this.engine.closeForgotPasswordModal()}
                      class="checkout-button-secondary text-sm py-2 px-5"
                    >
                      ${this.engine.t("checkout.close", "Close")}
                    </button>
                  </div>
                `
              : html`
                  <p class="text-sm text-gray-600 mb-4">
                    ${this.engine.t("checkout.resetPasswordPrompt", "We'll send a password reset link to your email address.")}
                  </p>
                  <div class="mb-4">
                    <label for="forgot-password-email" class="checkout-label-compact">
                      ${this.engine.t("checkout.email", "Email")}
                    </label>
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
                      ${this.engine.t("checkout.cancel", "Cancel")}
                    </button>
                    <button
                      type="button"
                      @click=${() => void this.engine.sendForgotPasswordEmail()}
                      class="flex-1 checkout-button-primary text-sm py-2 px-4"
                    >
                      ${this.engine.t("checkout.sendResetLink", "Send reset link")}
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
