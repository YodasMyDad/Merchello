import { html, nothing, type TemplateResult } from "lit";
import { customElement, property } from "lit/decorators.js";
import type { CheckoutEngine } from "../engine/checkout-engine.js";
import { LightDomElement } from "./light-dom-element.js";

@customElement("merchello-contact-section")
export class MerchelloContactSectionElement extends LightDomElement {
  @property({ attribute: false })
  public engine!: CheckoutEngine;

  protected override render(): TemplateResult | typeof nothing {
    if (!this.engine) return nothing;
    const s = this.engine.state;
    const emailError = s.errors.email;
    const passwordError = s.errors.password;

    return html`
      <section class="checkout-section" aria-labelledby="checkout-contact-heading">
        <div class="flex items-center justify-between gap-2 mb-3">
          <h2 id="checkout-contact-heading" class="font-heading text-lg font-semibold text-gray-900">
            ${this.engine.t("checkout.contact", "Contact")}
          </h2>

          ${s.isLoggedIn
            ? html`
                <button
                  type="button"
                  @click=${() => void this.engine.signOut()}
                  class="text-xs font-medium text-accent hover:underline py-2 px-1 -my-2"
                >
                  ${this.engine.t("checkout.signOut", "Sign out")}
                </button>
              `
            : html`
                <button
                  type="button"
                  @click=${() => this.engine.toggleSignInPanel()}
                  class="text-xs font-medium text-accent hover:underline py-2 px-1 -my-2"
                >
                  ${s.isSignInPanelOpen
                    ? this.engine.t("checkout.continueAsGuest", "Continue as guest")
                    : this.engine.t("checkout.haveAccountSignIn", "Have an account? Sign in")}
                </button>
              `}
        </div>

        ${s.isLoggedIn
          ? html`
              <div class="flex items-center justify-between gap-3 rounded-lg border border-gray-200 bg-gray-50 px-3.5 py-2.5 mb-3">
                <div class="min-w-0">
                  <p class="text-xs text-gray-500">${this.engine.t("checkout.signedInAs", "Signed in as")}</p>
                  <p class="text-sm font-medium text-gray-900 truncate">${s.email}</p>
                </div>
                <span class="inline-flex items-center rounded-full bg-green-100 px-2 py-0.5 text-xs font-medium text-green-800">
                  ${this.engine.t("checkout.account", "Account")}
                </span>
              </div>
            `
          : html`
              <div class="mb-3">
                <label for="checkout-email" class="checkout-label-compact">
                  ${this.engine.t("checkout.email", "Email address")} <span class="text-red-500" aria-hidden="true">*</span>
                </label>
                <input
                  id="checkout-email"
                  name="email"
                  type="email"
                  autocomplete="email"
                  inputmode="email"
                  required
                  .value=${s.email}
                  @input=${(e: Event) => this.engine.setEmail((e.target as HTMLInputElement).value)}
                  @blur=${() => void this.engine.onEmailBlur()}
                  placeholder=${this.engine.t("checkout.emailPlaceholder", "you@example.com")}
                  aria-invalid=${emailError ? "true" : "false"}
                  aria-describedby=${emailError ? "checkout-email-error" : nothing}
                  class="checkout-input-compact ${emailError ? "checkout-input-error" : ""}"
                />
                ${emailError
                  ? html`<p id="checkout-email-error" role="alert" class="checkout-error text-xs">${emailError}</p>`
                  : nothing}
              </div>

              ${s.isSignInPanelOpen ? this._renderSignInPanel() : nothing}
              ${!s.isSignInPanelOpen ? this._renderCreateAccountBox(passwordError) : nothing}
            `}

        <label for="checkout-accepts-marketing" class="inline-flex items-center gap-2.5 mt-1 cursor-pointer select-none">
          <input
            id="checkout-accepts-marketing"
            type="checkbox"
            .checked=${s.acceptsMarketing}
            aria-describedby=${s.requireMarketingDoubleOptIn && s.acceptsMarketing
              ? "checkout-marketing-double-optin-hint"
              : nothing}
            @change=${(e: Event) => this.engine.setAcceptsMarketing((e.target as HTMLInputElement).checked)}
            class="w-4 h-4 rounded border-gray-300 text-accent focus:ring-accent"
          />
          <span class="text-sm text-gray-600">${this.engine.t("checkout.acceptsMarketing", "Email me with news and offers")}</span>
        </label>
        ${s.requireMarketingDoubleOptIn && s.acceptsMarketing
          ? html`
              <p id="checkout-marketing-double-optin-hint" class="text-xs text-gray-500 mt-1 ms-6">
                ${this.engine.t(
                  "checkout.marketingDoubleOptInHint",
                  "We'll email you a quick confirmation link before activating your marketing subscription.",
                )}
              </p>
            `
          : nothing}
      </section>
    `;
  }

  private _renderSignInPanel(): TemplateResult {
    const s = this.engine.state;
    return html`
      <div class="mb-4 rounded-lg border border-gray-200 bg-gray-50 p-4 space-y-3 checkout-animate-fade-in">
        <div>
          <label for="checkout-signin-password" class="checkout-label-compact">
            ${this.engine.t("checkout.password", "Password")}
          </label>
          <input
            id="checkout-signin-password"
            type="password"
            autocomplete="current-password"
            .value=${s.signInPassword}
            @input=${(e: Event) => this.engine.setSignInPassword((e.target as HTMLInputElement).value)}
            @keydown=${(e: KeyboardEvent) => {
              if (e.key === "Enter") {
                e.preventDefault();
                void this.engine.signIn();
              }
            }}
            placeholder=${this.engine.t("checkout.enterPassword", "Enter your password")}
            aria-invalid=${s.signInError ? "true" : "false"}
            aria-describedby=${s.signInError ? "checkout-signin-error" : nothing}
            class="checkout-input-compact ${s.signInError ? "checkout-input-error" : ""}"
          />
        </div>

        ${s.signInError
          ? html`<p id="checkout-signin-error" role="alert" class="text-xs text-red-600">${s.signInError}</p>`
          : nothing}

        <div class="flex items-center justify-between gap-3">
          <button
            type="button"
            @click=${() => void this.engine.signIn()}
            ?disabled=${s.isSigningIn}
            class="px-4 py-2 rounded-lg bg-primary text-white text-sm font-medium hover:opacity-90 disabled:opacity-50 transition-opacity"
          >
            ${s.isSigningIn
              ? this.engine.t("checkout.signingIn", "Signing in...")
              : this.engine.t("checkout.signIn", "Sign in")}
          </button>

          <button
            type="button"
            @click=${() => this.engine.openForgotPasswordModal()}
            class="text-xs text-accent hover:underline"
          >
            ${this.engine.t("checkout.forgotPassword", "Forgot password?")}
          </button>
        </div>
      </div>
    `;
  }

  private _renderCreateAccountBox(passwordError?: string): TemplateResult {
    const s = this.engine.state;
    const isSubscriptionRequired = this.engine.hasSubscriptionItems && !s.isLoggedIn;
    const isAccountRequired = (s.hasDigitalProducts || this.engine.hasSubscriptionItems) && !s.isLoggedIn;

    return html`
      <div class="mb-3">
        ${isAccountRequired
          ? html`
              <div class="rounded-lg border border-blue-200 bg-blue-50 px-3.5 py-2.5 mb-3 text-xs text-blue-900">
                <strong class="font-semibold">
                  ${isSubscriptionRequired
                    ? this.engine.t("checkout.accountRequiredSubscriptions", "Account required for recurring subscriptions.")
                    : this.engine.t("checkout.accountRequiredDigital", "Account required for digital downloads.")}
                </strong>
                ${this.engine.t("checkout.createPasswordOrPrefix", "Create a password below or")}
                <button
                  type="button"
                  @click=${() => this.engine.toggleSignInPanel(true)}
                  class="underline font-medium ms-0.5"
                >
                  ${this.engine.t("checkout.signInExistingAccount", "sign in to an existing account")}
                </button>
                ${isSubscriptionRequired
                  ? this.engine.t(
                      "checkout.accountRequiredSubscriptionsSuffix",
                      "so you can manage or cancel your subscription anytime.",
                    )
                  : this.engine.t("checkout.accountRequiredDigitalSuffix", "so you can access your files anytime.")}
              </div>
            `
          : html`
              <label class="inline-flex items-center gap-2.5 cursor-pointer select-none mb-2">
                <input
                  type="checkbox"
                  .checked=${s.createAccount}
                  @change=${(e: Event) => this.engine.setCreateAccount((e.target as HTMLInputElement).checked)}
                  class="w-4 h-4 rounded border-gray-300 text-accent focus:ring-accent"
                />
                <span class="text-sm text-gray-700">
                  ${this.engine.t("checkout.createAccountFaster", "Create an account for faster checkout")}
                </span>
              </label>
            `}

        ${s.createAccount || isAccountRequired
          ? html`
              <div class="rounded-lg border border-gray-200 bg-gray-50 p-3.5 space-y-2 mt-1">
                <label for="checkout-new-password" class="checkout-label-compact">
                  ${this.engine.t("checkout.createPassword", "Create a password")}
                  ${isAccountRequired ? html`<span class="text-red-500" aria-hidden="true">*</span>` : nothing}
                </label>
                <input
                  id="checkout-new-password"
                  type="password"
                  autocomplete="new-password"
                  .value=${s.newAccountPassword}
                  @input=${(e: Event) => this.engine.setNewAccountPassword((e.target as HTMLInputElement).value)}
                  placeholder=${this.engine.t("checkout.chooseStrongPassword", "Choose a strong password")}
                  aria-invalid=${passwordError || s.passwordErrors.length > 0 ? "true" : "false"}
                  aria-describedby=${passwordError || s.passwordErrors.length > 0 ? "checkout-new-password-error" : nothing}
                  class="checkout-input-compact ${passwordError || s.passwordErrors.length > 0
                    ? "checkout-input-error"
                    : s.isPasswordValid && s.newAccountPassword
                      ? "border-green-500"
                      : ""}"
                />

                ${s.isValidatingPassword
                  ? html`<p class="text-xs text-gray-500">${this.engine.t("checkout.checkingPassword", "Checking password requirements...")}</p>`
                  : nothing}
                ${passwordError || s.passwordErrors.length > 0
                  ? html`
                      <div id="checkout-new-password-error" role="alert" class="space-y-0.5">
                        ${passwordError ? html`<p class="text-xs text-red-600">${passwordError}</p>` : nothing}
                        ${s.passwordErrors.map((err) => html`<p class="text-xs text-red-600">${err}</p>`)}
                      </div>
                    `
                  : nothing}
                ${!s.isValidatingPassword && s.isPasswordValid && s.newAccountPassword
                  ? html`<p class="text-xs text-green-600 font-medium">${this.engine.t("checkout.passwordMeetsRequirements", "Password meets all requirements")}</p>`
                  : nothing}
              </div>
            `
          : nothing}
      </div>
    `;
  }
}

declare global {
  interface HTMLElementTagNameMap {
    "merchello-contact-section": MerchelloContactSectionElement;
  }
}
