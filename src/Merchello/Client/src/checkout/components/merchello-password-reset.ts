import { html, nothing, type TemplateResult } from "lit";
import { customElement, property, state } from "lit/decorators.js";
import { checkoutApi, resolveCheckoutBaseUrl } from "../api/checkout-api.js";
import { LightDomElement } from "./light-dom-element.js";

@customElement("merchello-password-reset")
export class MerchelloPasswordResetElement extends LightDomElement {
  @property({ type: String })
  public email = "";

  @property({ type: String })
  public token = "";

  @property({ type: String, attribute: "data-script-id" })
  public dataScriptId = "";

  @property({ attribute: false })
  public strings: Record<string, string> = {};

  @state()
  private _newPassword = "";

  @state()
  private _confirmPassword = "";

  @state()
  private _passwordErrors: string[] = [];

  @state()
  private _isPasswordValid = false;

  @state()
  private _isValidating = false;

  @state()
  private _isSubmitting = false;

  @state()
  private _isSuccess = false;

  @state()
  private _error = "";

  private _debounceTimer: number | null = null;
  private _validateAbort: AbortController | null = null;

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
  }

  private _t(key: string, fallback: string): string {
    const val = this.strings?.[key];
    return typeof val === "string" && val.trim().length > 0 ? val : fallback;
  }

  public override disconnectedCallback(): void {
    super.disconnectedCallback();
    if (this._debounceTimer !== null) {
      window.clearTimeout(this._debounceTimer);
      this._debounceTimer = null;
    }
    this._validateAbort?.abort();
    this._validateAbort = null;
  }

  private get _confirmError(): string {
    if (this._confirmPassword && this._confirmPassword !== this._newPassword) {
      return this._t("checkout.passwordsDoNotMatch", "Passwords do not match.");
    }
    return "";
  }

  private get _canSubmit(): boolean {
    return (
      this._isPasswordValid &&
      this._newPassword.length > 0 &&
      this._confirmPassword === this._newPassword &&
      !this._isSubmitting
    );
  }

  private _onPasswordInput(value: string): void {
    this._newPassword = value;
    this._error = "";
    if (this._debounceTimer !== null) {
      window.clearTimeout(this._debounceTimer);
      this._debounceTimer = null;
    }
    this._validateAbort?.abort();
    this._validateAbort = null;
    if (!value) {
      this._passwordErrors = [];
      this._isPasswordValid = false;
      this._isValidating = false;
      return;
    }
    this._isPasswordValid = false;
    this._debounceTimer = window.setTimeout(() => {
      this._debounceTimer = null;
      void this._validatePassword(value);
    }, 350);
  }

  private async _validatePassword(password: string): Promise<void> {
    this._validateAbort?.abort();
    const controller = new AbortController();
    this._validateAbort = controller;
    this._isValidating = true;
    try {
      const result = await checkoutApi.validatePassword(password, controller.signal);
      if (controller.signal.aborted || password !== this._newPassword) {
        return;
      }
      if (result.success === false || typeof result.isValid !== "boolean") {
        this._passwordErrors = [
          result.errorMessage ||
            result.message ||
            this._t("checkout.passwordValidationError", "Unable to validate password requirements."),
        ];
        this._isPasswordValid = false;
        return;
      }
      this._passwordErrors = result.errors ?? [];
      this._isPasswordValid = result.isValid;
    } catch {
      if (controller.signal.aborted || password !== this._newPassword) {
        return;
      }
      this._passwordErrors = [
        this._t("checkout.passwordValidationError", "Unable to validate password requirements."),
      ];
      this._isPasswordValid = false;
    } finally {
      if (this._validateAbort === controller) {
        this._validateAbort = null;
        this._isValidating = false;
      }
    }
  }

  private async _onSubmit(event: Event): Promise<void> {
    event.preventDefault();
    if (!this._canSubmit) return;

    this._isSubmitting = true;
    this._error = "";
    try {
      const result = await checkoutApi.resetPassword({
        email: this.email,
        token: this.token,
        newPassword: this._newPassword,
      });

      if (result.success) {
        this._isSuccess = true;
      } else {
        this._error = result.errorMessage || this._t("checkout.resetPasswordError", "Unable to reset password.");
        if (result.validationErrors && result.validationErrors.length > 0) {
          this._passwordErrors = result.validationErrors;
          this._isPasswordValid = false;
        }
      }
    } catch {
      this._error = this._t("checkout.genericTryAgainError", "An error occurred. Please try again.");
    } finally {
      this._isSubmitting = false;
    }
  }

  protected override render(): TemplateResult {
    if (this._isSuccess) {
      return html`
        <div class="bg-green-50 border border-green-200 rounded-xl p-5 space-y-4">
          <div class="flex items-start gap-3">
            <svg class="w-5 h-5 text-green-600 flex-shrink-0 mt-0.5" fill="none" stroke="currentColor" viewBox="0 0 24 24">
              <path stroke-linecap="round" stroke-linejoin="round" stroke-width="2" d="M9 12l2 2 4-4m6 2a9 9 0 11-18 0 9 9 0 0118 0z"></path>
            </svg>
            <div>
              <p class="text-green-800 text-sm font-semibold">
                ${this._t("checkout.passwordResetSuccessTitle", "Password reset successful")}
              </p>
              <p class="text-green-700 text-sm mt-1">
                ${this._t(
                  "checkout.passwordResetSuccessBody",
                  "Your password has been updated. You can now sign in with your new password.",
                )}
              </p>
            </div>
          </div>
          <div class="text-center">
            <a href="${resolveCheckoutBaseUrl()}" class="inline-block checkout-button-primary px-6 py-2.5 text-sm">
              ${this._t("checkout.returnToCheckout", "Return to checkout")}
            </a>
          </div>
        </div>
      `;
    }

    return html`
      <form @submit=${(e: Event) => void this._onSubmit(e)} class="space-y-4">
        ${this._error
          ? html`
              <div role="alert" class="bg-red-50 border border-red-200 rounded-lg p-3.5 text-sm text-red-700">
                ${this._error}
              </div>
            `
          : nothing}

        <div>
          <label for="newPassword" class="checkout-label-compact">
            ${this._t("checkout.newPassword", "New password")} <span class="text-red-500" aria-hidden="true">*</span>
          </label>
          <input
            id="newPassword"
            name="newPassword"
            type="password"
            required
            autocomplete="new-password"
            .value=${this._newPassword}
            @input=${(e: Event) => this._onPasswordInput((e.target as HTMLInputElement).value)}
            aria-invalid=${this._passwordErrors.length > 0 ? "true" : "false"}
            aria-describedby=${this._passwordErrors.length > 0 ? "newPassword-error" : nothing}
            class="checkout-input-compact ${this._passwordErrors.length > 0
              ? "checkout-input-error"
              : this._isPasswordValid && this._newPassword
                ? "border-green-500"
                : ""}"
          />
          ${this._isValidating
            ? html`<p class="text-xs text-gray-500 mt-1">${this._t("checkout.checkingPassword", "Checking password requirements...")}</p>`
            : nothing}
          ${this._passwordErrors.length > 0
            ? html`
                <div id="newPassword-error" role="alert" class="mt-1 space-y-0.5">
                  ${this._passwordErrors.map((err) => html`<p class="text-xs text-red-600">${err}</p>`)}
                </div>
              `
            : nothing}
          ${!this._isValidating && this._isPasswordValid && this._newPassword
            ? html`<p class="text-xs text-green-600 mt-1 font-medium">${this._t("checkout.passwordMeetsRequirements", "Password meets all requirements")}</p>`
            : nothing}
        </div>

        <div>
          <label for="confirmPassword" class="checkout-label-compact">
            ${this._t("checkout.confirmPassword", "Confirm password")} <span class="text-red-500" aria-hidden="true">*</span>
          </label>
          <input
            id="confirmPassword"
            name="confirmPassword"
            type="password"
            required
            autocomplete="new-password"
            .value=${this._confirmPassword}
            @input=${(e: Event) => {
              this._confirmPassword = (e.target as HTMLInputElement).value;
            }}
            aria-invalid=${this._confirmError ? "true" : "false"}
            aria-describedby=${this._confirmError ? "confirmPassword-error" : nothing}
            class="checkout-input-compact ${this._confirmError
              ? "checkout-input-error"
              : !this._confirmError && this._confirmPassword && this._confirmPassword === this._newPassword
                ? "border-green-500"
                : ""}"
          />
          ${this._confirmError
            ? html`<p id="confirmPassword-error" role="alert" class="text-xs text-red-600 mt-1">${this._confirmError}</p>`
            : nothing}
        </div>

        <button
          type="submit"
          class="w-full checkout-button-primary py-3 text-sm font-semibold"
          ?disabled=${!this._canSubmit}
        >
          ${this._isSubmitting
            ? this._t("checkout.resettingPassword", "Resetting password...")
            : this._t("checkout.resetPassword", "Reset Password")}
        </button>

        <p class="text-center">
          <a href="${resolveCheckoutBaseUrl()}" class="text-sm text-accent hover:underline">
            ${this._t("checkout.backToCheckout", "Back to checkout")}
          </a>
        </p>
      </form>
    `;
  }
}

declare global {
  interface HTMLElementTagNameMap {
    "merchello-password-reset": MerchelloPasswordResetElement;
  }
}
