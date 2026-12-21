import { html, nothing, type TemplateResult } from "lit";
import { customElement, property, state } from "lit/decorators.js";
import { checkoutApi, resolveCheckoutBaseUrl } from "../api/checkout-api.js";
import { noticeIcons, renderTextField, spinnerIcon } from "./form-fields.js";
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
  private _isPasswordVisible = false;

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

  /** One toggle reveals both fields, so the shopper can check they match (same control as checkout). */
  private _renderVisibilityToggle(): TemplateResult {
    const label = this._isPasswordVisible ? this._t("checkout.hide", "Hide") : this._t("checkout.show", "Show");
    return html`
      <button
        type="button"
        class="checkout-field-action"
        aria-pressed=${this._isPasswordVisible ? "true" : "false"}
        aria-controls="newPassword confirmPassword"
        aria-label="${label}: ${this._t("checkout.password", "Password")}"
        @click=${() => {
          this._isPasswordVisible = !this._isPasswordVisible;
        }}
      >
        ${label}
      </button>
    `;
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
        <div class="space-y-5">
          <div role="status" class="checkout-notice checkout-notice--success">
            ${noticeIcons.success}
            <div>
              <p class="font-semibold">
                ${this._t("checkout.passwordResetSuccessTitle", "Password reset successful")}
              </p>
              <p class="mt-0.5">
                ${this._t(
                  "checkout.passwordResetSuccessBody",
                  "Your password has been updated. You can now sign in with your new password.",
                )}
              </p>
            </div>
          </div>
          <a href="${resolveCheckoutBaseUrl()}" class="checkout-button-primary checkout-button-cta">
            ${this._t("checkout.returnToCheckout", "Return to checkout")}
          </a>
        </div>
      `;
    }

    const isNewPasswordConfirmed = !this._isValidating && this._isPasswordValid && Boolean(this._newPassword);
    const isConfirmMatching =
      !this._confirmError && Boolean(this._confirmPassword) && this._confirmPassword === this._newPassword;

    return html`
      <form @submit=${(e: Event) => void this._onSubmit(e)} class="space-y-3.5" novalidate>
        ${this._error
          ? html`
              <div role="alert" class="checkout-notice checkout-notice--error">
                ${noticeIcons.error}
                <p class="font-medium">${this._error}</p>
              </div>
            `
          : nothing}

        ${renderTextField({
          id: "newPassword",
          name: "newPassword",
          label: this._t("checkout.newPassword", "New password"),
          type: this._isPasswordVisible ? "text" : "password",
          trailing: this._renderVisibilityToggle(),
          autocomplete: "new-password",
          isRequired: true,
          value: this._newPassword,
          // While re-checking, show the neutral "Checking..." hint instead of errors for the previous value.
          error: this._isValidating ? "" : this._passwordErrors.join(" "),
          isValid: isNewPasswordConfirmed,
          hint: this._isValidating
            ? this._t("checkout.checkingPassword", "Checking password requirements...")
            : isNewPasswordConfirmed
              ? this._t("checkout.passwordMeetsRequirements", "Password meets all requirements")
              : undefined,
          onInput: (e: Event) => this._onPasswordInput((e.target as HTMLInputElement).value),
        })}

        ${renderTextField({
          id: "confirmPassword",
          name: "confirmPassword",
          label: this._t("checkout.confirmPassword", "Confirm password"),
          type: this._isPasswordVisible ? "text" : "password",
          autocomplete: "new-password",
          isRequired: true,
          value: this._confirmPassword,
          error: this._confirmError,
          isValid: isConfirmMatching,
          onInput: (e: Event) => {
            this._confirmPassword = (e.target as HTMLInputElement).value;
          },
        })}

        <div class="pt-2">
          <button
            type="submit"
            class="checkout-button-primary checkout-button-cta"
            ?disabled=${!this._canSubmit}
            aria-busy=${this._isSubmitting ? "true" : "false"}
          >
            ${this._isSubmitting
              ? html`${spinnerIcon()}<span>${this._t("checkout.resettingPassword", "Resetting password...")}</span>`
              : this._t("checkout.resetPassword", "Reset Password")}
          </button>
        </div>

        <p class="text-center pt-1">
          <a href="${resolveCheckoutBaseUrl()}" class="checkout-link text-sm">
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
