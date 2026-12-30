import { html, nothing, type TemplateResult } from "lit";
import { customElement, property, state } from "lit/decorators.js";
import type { CheckoutEngine } from "../engine/checkout-engine.js";
import { noticeIcons, renderTextField, spinnerIcon } from "./form-fields.js";
import { LightDomElement } from "./light-dom-element.js";

@customElement("merchello-contact-section")
export class MerchelloContactSectionElement extends LightDomElement {
  @property({ attribute: false })
  public engine!: CheckoutEngine;

  @state()
  private _isNewPasswordVisible = false;

  @state()
  private _isSignInPasswordVisible = false;

  /** Requirement feedback stays neutral while the shopper is still typing; it only turns into an error after they leave the field. */
  @state()
  private _hasLeftNewPassword = false;

  protected override render(): TemplateResult | typeof nothing {
    if (!this.engine) return nothing;
    const s = this.engine.state;
    const isGuestOnly = this.engine.isGuestOnlyMode;
    const showSignedIn = s.isLoggedIn && !isGuestOnly;

    return html`
      <section class="checkout-section" aria-labelledby="checkout-contact-heading">
        <div class="checkout-section-header">
          <h2 id="checkout-contact-heading" class="checkout-section-title">
            ${this.engine.t("checkout.contact", "Contact")}
          </h2>

          ${showSignedIn
            ? html`
                <button
                  type="button"
                  @click=${() => void this.engine.signOut()}
                  class="checkout-link text-sm py-2.5 -my-1.5"
                >
                  ${this.engine.t("checkout.signOut", "Sign out")}
                </button>
              `
            : isGuestOnly
              ? nothing
              : html`
                  <button
                    type="button"
                    @click=${() => this.engine.toggleSignInPanel()}
                    aria-expanded=${s.isSignInPanelOpen ? "true" : "false"}
                    aria-controls="checkout-signin-panel"
                    class="checkout-link text-sm py-2.5 -my-1.5"
                  >
                    ${s.isSignInPanelOpen
                      ? this.engine.isAccountRequired
                        ? this.engine.t("checkout.createAnAccount", "Create an account")
                        : this.engine.t("checkout.continueAsGuest", "Continue as guest")
                      : this.engine.t("checkout.haveAccountSignIn", "Have an account? Sign in")}
                  </button>
                `}
        </div>

        ${showSignedIn ? this._renderSignedIn() : this._renderGuest()}

        ${s.showMarketingOptIn
          ? html`
              <div class="mt-3.5">
                <label for="checkout-accepts-marketing" class="checkout-check">
                  <input
                    id="checkout-accepts-marketing"
                    type="checkbox"
                    autocomplete="off"
                    .checked=${s.acceptsMarketing}
                    aria-describedby=${s.requireMarketingDoubleOptIn && s.acceptsMarketing
                      ? "checkout-marketing-double-optin-hint"
                      : nothing}
                    @change=${(e: Event) => this.engine.setAcceptsMarketing((e.target as HTMLInputElement).checked)}
                  />
                  <span>${this.engine.t("checkout.acceptsMarketing", "Email me with news and offers")}</span>
                </label>
                ${s.requireMarketingDoubleOptIn && s.acceptsMarketing
                  ? html`
                      <p id="checkout-marketing-double-optin-hint" class="checkout-field-hint ms-[1.875rem]">
                        ${this.engine.t(
                          "checkout.marketingDoubleOptInHint",
                          "We'll email you a quick confirmation link before activating your marketing subscription.",
                        )}
                      </p>
                    `
                  : nothing}
              </div>
            `
          : nothing}

        ${!showSignedIn && !s.isSignInPanelOpen && !isGuestOnly
          ? this._renderCreateAccount()
          : nothing}
      </section>
    `;
  }

  private _renderSignedIn(): TemplateResult {
    const s = this.engine.state;
    return html`
      <div class="checkout-panel flex items-center gap-3">
        <span
          class="flex h-9 w-9 flex-shrink-0 items-center justify-center rounded-full bg-gray-200 text-gray-600"
          aria-hidden="true"
        >
          <svg class="w-5 h-5" fill="none" stroke="currentColor" viewBox="0 0 24 24">
            <path stroke-linecap="round" stroke-linejoin="round" stroke-width="1.75" d="M16 7a4 4 0 11-8 0 4 4 0 018 0zM12 14a7 7 0 00-7 7h14a7 7 0 00-7-7z"></path>
          </svg>
        </span>
        <div class="min-w-0">
          <p class="text-xs text-gray-500">${this.engine.t("checkout.signedInAs", "Signed in as")}</p>
          <p class="text-sm font-medium text-gray-900 truncate">${s.email}</p>
        </div>
      </div>
    `;
  }

  private _renderGuest(): TemplateResult {
    const s = this.engine.state;
    return html`
      ${renderTextField({
        id: "checkout-email",
        name: "email",
        type: "email",
        label: this.engine.t("checkout.email", "Email address"),
        value: s.email,
        autocomplete: "email",
        inputmode: "email",
        autocapitalize: "off",
        spellcheck: false,
        enterkeyhint: "next",
        placeholder: this.engine.t("checkout.emailPlaceholder", "you@example.com"),
        isRequired: true,
        error: s.errors.email,
        onInput: (e: Event) => this.engine.setEmail((e.target as HTMLInputElement).value),
        onBlur: () => void this.engine.onEmailBlur(),
      })}
      ${s.isSignInPanelOpen ? this._renderSignInPanel() : nothing}
    `;
  }

  private _renderVisibilityToggle(isVisible: boolean, toggle: () => void, controls: string): TemplateResult {
    return html`
      <button
        type="button"
        class="checkout-field-action"
        aria-pressed=${isVisible ? "true" : "false"}
        aria-controls=${controls}
        aria-label="${isVisible ? this.engine.t("checkout.hide", "Hide") : this.engine.t("checkout.show", "Show")}: ${this.engine.t("checkout.password", "Password")}"
        @click=${toggle}
      >
        ${isVisible ? this.engine.t("checkout.hide", "Hide") : this.engine.t("checkout.show", "Show")}
      </button>
    `;
  }

  private _renderSignInPanel(): TemplateResult {
    const s = this.engine.state;
    return html`
      <div id="checkout-signin-panel" class="checkout-panel mt-3 space-y-3 checkout-animate-slide-down">
        ${renderTextField({
          id: "checkout-signin-password",
          type: this._isSignInPasswordVisible ? "text" : "password",
          label: this.engine.t("checkout.password", "Password"),
          value: s.signInPassword,
          autocomplete: "current-password",
          autocapitalize: "off",
          spellcheck: false,
          enterkeyhint: "go",
          error: s.signInError || undefined,
          trailing: this._renderVisibilityToggle(
            this._isSignInPasswordVisible,
            () => (this._isSignInPasswordVisible = !this._isSignInPasswordVisible),
            "checkout-signin-password",
          ),
          onInput: (e: Event) => this.engine.setSignInPassword((e.target as HTMLInputElement).value),
          onKeydown: (e: KeyboardEvent) => {
            if (e.key === "Enter") {
              e.preventDefault();
              void this.engine.signIn();
            }
          },
        })}

        <div class="flex items-center justify-between gap-3">
          <button
            type="button"
            @click=${() => void this.engine.signIn()}
            ?disabled=${s.isSigningIn}
            aria-busy=${s.isSigningIn ? "true" : "false"}
            class="checkout-button-primary py-2.5"
          >
            ${s.isSigningIn ? spinnerIcon("h-4 w-4") : nothing}
            <span>
              ${s.isSigningIn
                ? this.engine.t("checkout.signingIn", "Signing in...")
                : this.engine.t("checkout.signIn", "Sign in")}
            </span>
          </button>

          <button
            type="button"
            @click=${() => this.engine.openForgotPasswordModal()}
            class="checkout-link text-sm py-2.5 -my-1.5"
          >
            ${this.engine.t("checkout.forgotPassword", "Forgot password?")}
          </button>
        </div>
      </div>
    `;
  }

  private _renderCreateAccount(): TemplateResult {
    const s = this.engine.state;
    const passwordError = s.errors.password;
    const isSubscriptionRequired = this.engine.hasSubscriptionItems;
    const isAccountRequired = this.engine.isAccountRequired;
    const hasRequirementFeedback = s.passwordErrors.length > 0;
    const showRequirementsAsError = this._hasLeftNewPassword && hasRequirementFeedback;
    const isPasswordAccepted = !s.isValidatingPassword && s.isPasswordValid && Boolean(s.newAccountPassword);
    const fieldError = passwordError || (showRequirementsAsError ? s.passwordErrors[0] : undefined);
    const remainingRequirements = passwordError
      ? s.passwordErrors.filter((err) => err !== passwordError)
      : showRequirementsAsError
        ? s.passwordErrors.slice(1)
        : s.passwordErrors;

    return html`
      <div class="mt-3">
        ${isAccountRequired
          ? html`
              <div class="checkout-notice checkout-notice--info mt-4">
                ${noticeIcons.info}
                <p>
                  <strong class="font-semibold">
                    ${isSubscriptionRequired
                      ? this.engine.t("checkout.accountRequiredSubscriptions", "Account required for recurring subscriptions.")
                      : s.hasDigitalProducts
                        ? this.engine.t("checkout.accountRequiredDigital", "Account required for digital downloads.")
                        : this.engine.t("checkout.accountRequiredStorePolicy", "Account required to check out.")}
                  </strong>
                  ${this.engine.t("checkout.createPasswordOrPrefix", "Create a password below or")}
                  <button
                    type="button"
                    @click=${() => this.engine.toggleSignInPanel(true)}
                    class="underline font-medium"
                  >
                    ${this.engine.t("checkout.signInExistingAccount", "sign in to an existing account")}
                  </button>
                  ${isSubscriptionRequired
                    ? this.engine.t(
                        "checkout.accountRequiredSubscriptionsSuffix",
                        "so you can manage or cancel your subscription anytime.",
                      )
                    : s.hasDigitalProducts
                      ? this.engine.t("checkout.accountRequiredDigitalSuffix", "so you can access your files anytime.")
                      : this.engine.t("checkout.accountRequiredStorePolicySuffix", "to track your orders and complete checkout.")}
                </p>
              </div>
            `
          : html`
              <label class="checkout-check">
                <input
                  type="checkbox"
                  autocomplete="off"
                  .checked=${s.createAccount}
                  aria-expanded=${s.createAccount ? "true" : "false"}
                  aria-controls="checkout-create-account-panel"
                  @change=${(e: Event) => this.engine.setCreateAccount((e.target as HTMLInputElement).checked)}
                />
                <span>${this.engine.t("checkout.createAccountFaster", "Create an account for faster checkout")}</span>
              </label>
            `}

        ${s.createAccount || isAccountRequired
          ? html`
              <div id="checkout-create-account-panel" class="mt-3 checkout-animate-slide-down">
                ${renderTextField({
                  id: "checkout-new-password",
                  type: this._isNewPasswordVisible ? "text" : "password",
                  label: this.engine.t("checkout.createPassword", "Create a password"),
                  value: s.newAccountPassword,
                  autocomplete: "new-password",
                  autocapitalize: "off",
                  spellcheck: false,
                  isRequired: isAccountRequired,
                  isValid: isPasswordAccepted,
                  error: fieldError,
                  trailing: this._renderVisibilityToggle(
                    this._isNewPasswordVisible,
                    () => (this._isNewPasswordVisible = !this._isNewPasswordVisible),
                    "checkout-new-password",
                  ),
                  onInput: (e: Event) => this.engine.setNewAccountPassword((e.target as HTMLInputElement).value),
                  onFocus: () => (this._hasLeftNewPassword = false),
                  onBlur: () => (this._hasLeftNewPassword = true),
                })}

                <div aria-live="polite">
                  ${s.isValidatingPassword
                    ? html`<p class="checkout-field-hint">${this.engine.t("checkout.checkingPassword", "Checking password requirements...")}</p>`
                    : nothing}
                  ${remainingRequirements.length > 0
                    ? html`
                        <ul class="mt-1.5 space-y-0.5">
                          ${remainingRequirements.map(
                            (err) => html`
                              <li class="text-[0.8125rem] leading-snug ${showRequirementsAsError || passwordError ? "text-error" : "text-gray-500"}">
                                ${err}
                              </li>
                            `,
                          )}
                        </ul>
                      `
                    : nothing}
                  ${isPasswordAccepted
                    ? html`
                        <p class="checkout-field-hint flex items-center gap-1.5 checkout-text-success font-medium">
                          <svg class="w-4 h-4 flex-shrink-0" fill="none" stroke="currentColor" viewBox="0 0 24 24" aria-hidden="true">
                            <path stroke-linecap="round" stroke-linejoin="round" stroke-width="2.5" d="M5 13l4 4L19 7"></path>
                          </svg>
                          ${this.engine.t("checkout.passwordMeetsRequirements", "Password meets all requirements")}
                        </p>
                      `
                    : nothing}
                </div>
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
