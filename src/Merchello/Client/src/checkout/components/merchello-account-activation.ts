import { html, nothing, type TemplateResult } from "lit";
import { customElement, property, state } from "lit/decorators.js";
import { checkoutApi, resolveActiveStoreKey } from "../api/checkout-api.js";
import { isValidRedirectUrl } from "../utils/security.js";
import { noticeIcons, renderTextField, spinnerIcon } from "./form-fields.js";
import { LightDomElement } from "./light-dom-element.js";

interface CompleteAccountActivationResponse {
  success: boolean;
  status?: string;
  maskedEmail?: string | null;
  errorMessage?: string | null;
  errorMessageKey?: string | null;
  validationErrors?: string[] | null;
  accountUrl?: string | null;
}

@customElement("merchello-account-activation")
export class MerchelloAccountActivationElement extends LightDomElement {
  @property({ type: String })
  public token = "";

  @property({ type: String, attribute: "masked-email" })
  public maskedEmail = "";

  @property({ type: String, attribute: "action-url" })
  public actionUrl = "/account/activate";

  @property({ type: String, attribute: "account-url" })
  public accountUrl = "/account";

  @property({ type: String, attribute: "store-home-url" })
  public storeHomeUrl = "/";

  @property({ type: String, attribute: "antiforgery-token" })
  public antiforgeryToken = "";

  @property({ type: String, attribute: "antiforgery-header-name" })
  public antiforgeryHeaderName = "RequestVerificationToken";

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
  private _resolvedAccountUrl = "";

  @state()
  private _isPasswordVisible = false;

  @state()
  private _error = "";

  private _debounceTimer: number | null = null;
  private _validateAbort: AbortController | null = null;
  private _inFlightValidationPromise: Promise<void> | null = null;

  public override connectedCallback(): void {
    super.connectedCallback();
    // Strip the single-use activation token from the address bar so it isn't leaked via Referer or browser history.
    if (typeof window !== "undefined" && window.location.search.includes("token=")) {
      try {
        const cleaned = new URL(window.location.href);
        cleaned.searchParams.delete("token");
        const nextUrl = `${cleaned.pathname}${cleaned.search}${cleaned.hash}`;
        window.history.replaceState(window.history.state, document.title, nextUrl);
      } catch {
        // Ignore history restrictions
      }
    }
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

  public override disconnectedCallback(): void {
    super.disconnectedCallback();
    if (this._debounceTimer !== null) {
      window.clearTimeout(this._debounceTimer);
      this._debounceTimer = null;
    }
    this._validateAbort?.abort();
    this._validateAbort = null;
    this._inFlightValidationPromise = null;
  }

  private _t(key: string, fallback: string): string {
    const val = this.strings?.[key];
    return typeof val === "string" && val.trim().length > 0 ? val : fallback;
  }

  private get _confirmError(): string {
    if (this._confirmPassword && this._confirmPassword !== this._newPassword) {
      return this._t("checkout.passwordsDoNotMatch", "Passwords do not match.");
    }
    return "";
  }

  private get _canSubmit(): boolean {
    const validationPending = this._debounceTimer !== null || this._isValidating;
    return (
      Boolean(this.token) &&
      (this._isPasswordValid || validationPending) &&
      this._newPassword.length > 0 &&
      this._confirmPassword === this._newPassword &&
      !this._isSubmitting
    );
  }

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
    this._inFlightValidationPromise = null;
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

  private _validatePassword(password: string): Promise<void> {
    this._validateAbort?.abort();
    const controller = new AbortController();
    this._validateAbort = controller;
    this._isValidating = true;
    let run: Promise<void> | null = null;
    run = (async () => {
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
        if (this._inFlightValidationPromise === run) {
          this._inFlightValidationPromise = null;
        }
      }
    })();
    this._inFlightValidationPromise = run;
    return run;
  }

  private _resolveSafeAccountUrl(candidate: string | null | undefined): string {
    const trimmed = candidate?.trim();
    if (trimmed && isValidRedirectUrl(trimmed, { allowExternal: false })) {
      return trimmed;
    }
    const fallback = this.accountUrl?.trim();
    if (fallback && isValidRedirectUrl(fallback, { allowExternal: false })) {
      return fallback;
    }
    return "/account";
  }

  private _resolveSafeStoreHomeUrl(): string {
    const candidate = this.storeHomeUrl?.trim();
    return candidate && isValidRedirectUrl(candidate, { allowExternal: false }) ? candidate : "/";
  }

  private async _onSubmit(event: Event): Promise<void> {
    event.preventDefault();
    if (this._isSubmitting || !this.token) return;
    if (!this._newPassword || this._confirmPassword !== this._newPassword) return;

    // If user pasted a valid password and submitted before the 350ms debounce elapsed
    // or while password validation is already in flight, await validation before gating.
    if (this._debounceTimer !== null) {
      window.clearTimeout(this._debounceTimer);
      this._debounceTimer = null;
      await this._validatePassword(this._newPassword);
    } else if (this._inFlightValidationPromise) {
      await this._inFlightValidationPromise;
    }
    if (!this._isPasswordValid && !this._isValidating && this._passwordErrors.length === 0) {
      await this._validatePassword(this._newPassword);
    }

    if (!this._isPasswordValid) return;

    this._isSubmitting = true;
    this._error = "";
    try {
      const headers: Record<string, string> = {
        "Content-Type": "application/json",
        "X-Requested-With": "XMLHttpRequest",
      };
      const storeKey = resolveActiveStoreKey();
      if (storeKey) {
        headers["X-Merchello-Store"] = storeKey;
      }
      if (this.antiforgeryToken) {
        headers[this.antiforgeryHeaderName || "RequestVerificationToken"] = this.antiforgeryToken;
      }

      const response = await fetch(this.actionUrl || "/account/activate", {
        method: "POST",
        credentials: "same-origin",
        headers,
        body: JSON.stringify({
          token: this.token,
          newPassword: this._newPassword,
        }),
      });

      let result: CompleteAccountActivationResponse | null = null;
      try {
        result = (await response.json()) as CompleteAccountActivationResponse;
      } catch {
        result = null;
      }

      if (response.ok && result?.success) {
        this._resolvedAccountUrl = this._resolveSafeAccountUrl(result.accountUrl);
        this._isSuccess = true;
        return;
      }

      if (result?.validationErrors && result.validationErrors.length > 0) {
        this._passwordErrors = result.validationErrors;
        this._isPasswordValid = false;
      }

      const fallbackErr =
        result?.errorMessage ||
        this._t("checkout.accountActivationError", "Unable to activate your account. Please try again.");
      this._error = result?.errorMessageKey
        ? this._t(result.errorMessageKey, fallbackErr)
        : fallbackErr;
    } catch {
      this._error = this._t("checkout.genericTryAgainError", "An error occurred. Please try again.");
    } finally {
      this._isSubmitting = false;
    }
  }

  protected override render(): TemplateResult {
    if (this._isSuccess) {
      const targetAccountUrl = this._resolveSafeAccountUrl(this._resolvedAccountUrl);
      const safeStoreHomeUrl = this._resolveSafeStoreHomeUrl();
      return html`
        <div class="space-y-5">
          <div role="status" class="checkout-notice checkout-notice--success">
            ${noticeIcons.success}
            <div>
              <p class="font-semibold">
                ${this._t("checkout.accountActivationSuccessTitle", "Account activated")}
              </p>
              <p class="mt-0.5">
                ${this._t(
                  "checkout.accountActivationSuccessBody",
                  "Your password has been saved and your order history is now linked to your account.",
                )}
              </p>
            </div>
          </div>
          <a href="${targetAccountUrl}" class="checkout-button-primary checkout-button-cta">
            ${this._t("checkout.goToAccount", "Go to your account")}
          </a>
          <p class="text-center">
            <a href="${safeStoreHomeUrl}" class="checkout-link text-sm">
              ${this._t("checkout.returnToStore", "Return to store")}
            </a>
          </p>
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
          label: this._t("checkout.choosePassword", "Choose a password"),
          type: this._isPasswordVisible ? "text" : "password",
          trailing: this._renderVisibilityToggle(),
          autocomplete: "new-password",
          isRequired: true,
          value: this._newPassword,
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
              ? html`${spinnerIcon()}<span>${this._t("checkout.activatingAccount", "Activating account...")}</span>`
              : this._t("checkout.activateAccountButton", "Activate Account")}
          </button>
        </div>

        <p class="text-center pt-1">
          <a href="${this._resolveSafeStoreHomeUrl()}" class="checkout-link text-sm">
            ${this._t("checkout.returnToStore", "Return to store")}
          </a>
        </p>
      </form>
    `;
  }
}

declare global {
  interface HTMLElementTagNameMap {
    "merchello-account-activation": MerchelloAccountActivationElement;
  }
}
