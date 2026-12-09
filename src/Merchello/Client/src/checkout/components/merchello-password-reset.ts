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

  public override disconnectedCallback(): void {
    super.disconnectedCallback();
    if (this._debounceTimer !== null) window.clearTimeout(this._debounceTimer);
  }

  private get _confirmError(): string {
    if (this._confirmPassword && this._confirmPassword !== this._newPassword) {
      return "Passwords do not match.";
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
    }
    if (!value) {
      this._passwordErrors = [];
      this._isPasswordValid = false;
      this._isValidating = false;
      return;
    }
    this._debounceTimer = window.setTimeout(() => {
      void this._validatePassword(value);
    }, 350);
  }

  private async _validatePassword(password: string): Promise<void> {
    this._isValidating = true;
    try {
      const result = await checkoutApi.validatePassword(password);
      this._passwordErrors = result.errors ?? [];
      this._isPasswordValid = result.isValid;
    } catch {
      this._passwordErrors = ["Unable to validate password requirements."];
      this._isPasswordValid = false;
    } finally {
      this._isValidating = false;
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
        this._error = result.errorMessage || "Unable to reset password.";
        if (result.validationErrors && result.validationErrors.length > 0) {
          this._passwordErrors = result.validationErrors;
          this._isPasswordValid = false;
        }
      }
    } catch {
      this._error = "An error occurred. Please try again.";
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
              <p class="text-green-800 text-sm font-semibold">Password reset successful</p>
              <p class="text-green-700 text-sm mt-1">
                Your password has been updated. You can now sign in with your new password.
              </p>
            </div>
          </div>
          <div class="text-center">
            <a href="${resolveCheckoutBaseUrl()}" class="inline-block checkout-button-primary px-6 py-2.5 text-sm">
              Return to checkout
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
            New password <span class="text-red-500" aria-hidden="true">*</span>
          </label>
          <input
            id="newPassword"
            name="newPassword"
            type="password"
            required
            autocomplete="new-password"
            .value=${this._newPassword}
            @input=${(e: Event) => this._onPasswordInput((e.target as HTMLInputElement).value)}
            class="checkout-input-compact ${this._passwordErrors.length > 0
              ? "checkout-input-error"
              : this._isPasswordValid && this._newPassword
                ? "border-green-500"
                : ""}"
          />
          ${this._isValidating
            ? html`<p class="text-xs text-gray-500 mt-1">Checking password requirements...</p>`
            : nothing}
          ${this._passwordErrors.map((err) => html`<p class="text-xs text-red-600 mt-1">${err}</p>`)}
          ${!this._isValidating && this._isPasswordValid && this._newPassword
            ? html`<p class="text-xs text-green-600 mt-1 font-medium">Password meets all requirements</p>`
            : nothing}
        </div>

        <div>
          <label for="confirmPassword" class="checkout-label-compact">
            Confirm password <span class="text-red-500" aria-hidden="true">*</span>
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
            class="checkout-input-compact ${this._confirmError
              ? "checkout-input-error"
              : !this._confirmError && this._confirmPassword && this._confirmPassword === this._newPassword
                ? "border-green-500"
                : ""}"
          />
          ${this._confirmError ? html`<p role="alert" class="text-xs text-red-600 mt-1">${this._confirmError}</p>` : nothing}
        </div>

        <button
          type="submit"
          class="w-full checkout-button-primary py-3 text-sm font-semibold"
          ?disabled=${!this._canSubmit}
        >
          ${this._isSubmitting ? "Resetting password..." : "Reset password"}
        </button>

        <p class="text-center">
          <a href="${resolveCheckoutBaseUrl()}" class="text-sm text-accent hover:underline">Back to checkout</a>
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
