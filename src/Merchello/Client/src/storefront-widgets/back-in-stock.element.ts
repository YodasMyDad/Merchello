import { LitElement, html, css, nothing } from "lit";
import { property, state } from "lit/decorators.js";
import {
  MERCHELLO_EVENTS,
  buildRequestInit,
  defineCustomElement,
  dispatchMerchelloEvent,
  fetchWidgetLocalization,
  formatWidgetString,
  resolveStoreKey,
  resolveWidgetDirection,
  shouldFetchWidgetLocalization,
} from "./widget-utils.js";

export interface BackInStockProductStatus {
  productId: string;
  isWaitlistEnabled: boolean;
  canSubscribe: boolean;
  isInStock: boolean;
}

export interface BackInStockSubscribeResponse {
  success: boolean;
  alreadySubscribed: boolean;
  isWaitlistEnabled: boolean;
  message?: string | null;
}

export class MerchelloBackInStockElement extends LitElement {
  @property({ type: String, attribute: "product-id" })
  public productId = "";

  @property({ type: String })
  public email = "";

  @property({ type: String, attribute: "api-base" })
  public apiBase = "/api/merchello/storefront";

  @property({ type: String, attribute: "store-key" })
  public storeKey = "";

  @property({ type: String })
  public credentials: RequestCredentials = "same-origin";

  @property({ type: String })
  public culture = "";

  @state() private _status: BackInStockProductStatus | null = null;
  @state() private _isLoading = false;
  @state() private _isSubmitting = false;
  @state() private _emailInput = "";
  @state() private _websiteTrap = "";
  @state() private _successMessage = "";
  @state() private _errorMessage = "";
  @state() private _strings: Record<string, string> = {};
  @state() private _dir: "ltr" | "rtl" = "ltr";

  private _initialized = false;
  private _requestId = 0;
  private _abortController: AbortController | null = null;

  private readonly _onCountryChanged = (): void => {
    if (this.isConnected && this.productId?.trim()) {
      void this.refresh();
    }
  };

  override connectedCallback(): void {
    super.connectedCallback();
    window.addEventListener(MERCHELLO_EVENTS.COUNTRY_CHANGED, this._onCountryChanged);
    if (this.email && !this._emailInput) {
      this._emailInput = this.email;
    }
    void this._loadLocalization();
    if (this.productId?.trim()) {
      void this.refresh();
    }
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    window.removeEventListener(MERCHELLO_EVENTS.COUNTRY_CHANGED, this._onCountryChanged);
    this._abortController?.abort();
    this._abortController = null;
  }

  override updated(changed: Map<string, unknown>): void {
    if (!this._initialized) {
      this._initialized = true;
      return;
    }
    if (changed.has("culture")) {
      void this._loadLocalization();
    }
    if (changed.has("email") && this.email && !this._emailInput) {
      this._emailInput = this.email;
    }
    if ((changed.has("productId") || changed.has("storeKey")) && this.isConnected) {
      this._successMessage = "";
      this._errorMessage = "";
      if (this.productId?.trim()) {
        void this.refresh();
      } else {
        this._requestId += 1;
        this._abortController?.abort();
        this._abortController = null;
        this._status = null;
      }
    }
  }

  private async _loadLocalization(): Promise<void> {
    this._dir = resolveWidgetDirection(this.culture);
    if (!shouldFetchWidgetLocalization(this.culture)) return;
    const res = await fetchWidgetLocalization(
      this.apiBase,
      this.culture,
      resolveStoreKey(this.storeKey),
      this.credentials,
    );
    if (res) {
      this._strings = res.strings;
      this._dir = res.direction;
    }
  }

  private _t(key: string, fallback: string, ...args: Array<string | number>): string {
    return formatWidgetString(this._strings, key, fallback, ...args);
  }

  public async refresh(): Promise<void> {
    const id = this.productId?.trim();
    if (!id) return;

    const requestId = ++this._requestId;
    this._abortController?.abort();
    const controller = new AbortController();
    this._abortController = controller;
    this._isLoading = true;

    try {
      const res = await fetch(
        `${this.apiBase.replace(/\/+$/, "")}/back-in-stock/product/${encodeURIComponent(id)}/status`,
        buildRequestInit(resolveStoreKey(this.storeKey), this.credentials, { signal: controller.signal }),
      );
      if (requestId !== this._requestId || controller.signal.aborted) return;
      if (!res.ok) {
        this._status = null;
        return;
      }
      const data = (await res.json()) as BackInStockProductStatus;
      if (requestId !== this._requestId || controller.signal.aborted) return;
      this._status = data;
    } catch (err) {
      if (err instanceof DOMException && err.name === "AbortError") return;
      if (requestId === this._requestId) {
        this._status = null;
      }
    } finally {
      if (requestId === this._requestId) {
        this._isLoading = false;
      }
    }
  }

  private async _handleSubmit(e: Event): Promise<void> {
    e.preventDefault();
    if (this._isSubmitting || !this.productId?.trim()) return;

    const trimmedEmail = this._emailInput.trim();
    if (!trimmedEmail || !/^[^\s@]+@[^\s@]+\.[^\s@]+$/.test(trimmedEmail)) {
      this._errorMessage = this._t("widget.backInStockInvalidEmail", "Please enter a valid email address.");
      this._successMessage = "";
      return;
    }

    this._isSubmitting = true;
    this._errorMessage = "";
    this._successMessage = "";

    try {
      const res = await fetch(
        `${this.apiBase.replace(/\/+$/, "")}/back-in-stock/subscribe`,
        buildRequestInit(resolveStoreKey(this.storeKey), this.credentials, {
          method: "POST",
          headers: {
            "Content-Type": "application/json",
            "X-Requested-With": "fetch",
          },
          body: JSON.stringify({
            productId: this.productId.trim(),
            email: trimmedEmail,
            culture: this.culture?.trim() || null,
            website: this._websiteTrap || null,
          }),
        }),
      );

      let payload: BackInStockSubscribeResponse | null = null;
      try {
        payload = (await res.json()) as BackInStockSubscribeResponse;
      } catch {
        payload = null;
      }

      if (!res.ok || !payload?.success) {
        this._errorMessage =
          payload?.message ||
          this._t("widget.backInStockError", "Unable to subscribe right now. Please try again.");
        return;
      }

      this._successMessage =
        payload.alreadySubscribed
          ? this._t("widget.backInStockAlreadySubscribed", "You're already on the waitlist — we'll email you as soon as this item is back in stock.")
          : this._t("widget.backInStockSuccess", "You're on the list! We'll email you as soon as this item is back in stock.");

      dispatchMerchelloEvent("merchello:back-in-stock-subscribed", {
        productId: this.productId.trim(),
        alreadySubscribed: payload.alreadySubscribed,
      });
    } catch {
      this._errorMessage = this._t(
        "widget.backInStockError",
        "Unable to subscribe right now. Please try again.",
      );
    } finally {
      this._isSubmitting = false;
    }
  }

  override render() {
    if (this._isLoading && !this._status) {
      return nothing;
    }

    if (!this._status || !this._status.isWaitlistEnabled || !this._status.canSubscribe) {
      return nothing;
    }

    return html`
      <div class="card" part="container" dir=${this._dir}>
        <div class="header" part="header">
          <strong class="title" part="title">
            ${this._t("widget.backInStockHeading", "Notify me when back in stock")}
          </strong>
          <p class="subtitle" part="subtitle">
            ${this._t("widget.backInStockDescription", "Enter your email and we'll send a one-time alert as soon as this item is restocked.")}
          </p>
        </div>

        ${this._successMessage
          ? html`<div class="notice success" part="success" role="status">${this._successMessage}</div>`
          : html`
              <form class="form" part="form" @submit=${this._handleSubmit} novalidate>
                <input
                  type="text"
                  name="website"
                  tabindex="-1"
                  autocomplete="off"
                  aria-hidden="true"
                  class="hp"
                  .value=${this._websiteTrap}
                  @input=${(e: Event) => (this._websiteTrap = (e.target as HTMLInputElement).value)}
                />
                <label class="sr-only" for="bis-email">
                  ${this._t("widget.backInStockEmailLabel", "Email address")}
                </label>
                <input
                  id="bis-email"
                  type="email"
                  required
                  autocomplete="email"
                  part="input"
                  class="input"
                  aria-invalid=${this._errorMessage ? "true" : "false"}
                  aria-describedby=${this._errorMessage ? "bis-error" : nothing}
                  placeholder=${this._t("widget.backInStockEmailPlaceholder", "you@example.com")}
                  .value=${this._emailInput}
                  ?disabled=${this._isSubmitting}
                  @input=${(e: Event) => {
                    this._emailInput = (e.target as HTMLInputElement).value;
                    if (this._errorMessage) this._errorMessage = "";
                  }}
                />
                <button
                  type="submit"
                  part="button"
                  class="button"
                  ?disabled=${this._isSubmitting}
                >
                  ${this._isSubmitting
                    ? this._t("widget.backInStockSubmitting", "Saving...")
                    : this._t("widget.backInStockCta", "Notify Me")}
                </button>
              </form>
            `}

        ${this._errorMessage
          ? html`<div id="bis-error" class="notice error" part="error" role="alert">${this._errorMessage}</div>`
          : nothing}
      </div>
    `;
  }

  static override readonly styles = css`
    :host {
      display: block;
      font-family: var(--merchello-font, var(--merchello-font-family, system-ui, -apple-system, sans-serif));
      color: var(--merchello-ink, var(--merchello-text, #111827));
    }

    .card {
      padding: 1rem;
      border: 1px solid var(--merchello-border, #e5e7eb);
      border-radius: var(--merchello-radius, 0.75rem);
      background: var(--merchello-surface-subtle, var(--merchello-surface-alt, #f9fafb));
    }

    .title {
      display: block;
      font-size: 0.95rem;
      font-weight: 600;
      color: var(--merchello-ink, var(--merchello-text, #111827));
      margin-bottom: 0.25rem;
    }

    .subtitle {
      margin: 0 0 0.75rem;
      font-size: 0.85rem;
      color: var(--merchello-muted, var(--merchello-text-muted, #4b5563));
      line-height: 1.4;
    }

    .form {
      display: flex;
      gap: 0.5rem;
      flex-wrap: wrap;
    }

    .input {
      flex: 1 1 12rem;
      min-width: 0;
      padding: 0.6rem 0.75rem;
      border: 1px solid var(--merchello-border, #d1d5db);
      border-radius: var(--merchello-radius-sm, var(--merchello-radius, 0.5rem));
      background: var(--merchello-bg, var(--merchello-surface, #ffffff));
      color: var(--merchello-ink, var(--merchello-text, #111827));
      font: inherit;
      font-size: 1rem;
    }

    .input:focus-visible {
      outline: 2px solid var(--merchello-focus, var(--merchello-accent, var(--merchello-primary, #111827)));
      outline-offset: 2px;
    }

    .button {
      padding: 0.6rem 1.1rem;
      border: 0;
      border-radius: var(--merchello-radius-sm, var(--merchello-radius, 0.5rem));
      background: var(--merchello-accent, var(--merchello-primary, #111827));
      color: var(--merchello-accent-contrast, var(--merchello-primary-contrast, #ffffff));
      font: inherit;
      font-size: 0.9rem;
      font-weight: 600;
      cursor: pointer;
      transition: opacity 0.15s ease;
    }

    .button:hover:not(:disabled) {
      opacity: 0.9;
    }

    .button:focus-visible {
      outline: 2px solid var(--merchello-focus, var(--merchello-accent, var(--merchello-primary, #111827)));
      outline-offset: 2px;
    }

    .button:disabled {
      opacity: 0.6;
      cursor: not-allowed;
    }

    .notice {
      margin-top: 0.65rem;
      padding: 0.6rem 0.75rem;
      border-radius: var(--merchello-radius-sm, var(--merchello-radius, 0.5rem));
      font-size: 0.85rem;
    }

    .notice.success {
      background: var(--merchello-success-bg, color-mix(in srgb, var(--merchello-success, #0f6d43) 12%, var(--merchello-bg, var(--merchello-surface, #ffffff))));
      border: 1px solid var(--merchello-success-border, color-mix(in srgb, var(--merchello-success, #0f6d43) 40%, var(--merchello-border, #a7f3d0)));
      color: var(--merchello-success-text, var(--merchello-success, var(--merchello-ink, #065f46)));
    }

    .notice.error {
      background: var(--merchello-error-bg, color-mix(in srgb, var(--merchello-danger, #b91c1c) 12%, var(--merchello-bg, var(--merchello-surface, #ffffff))));
      border: 1px solid var(--merchello-error-border, color-mix(in srgb, var(--merchello-danger, #b91c1c) 40%, var(--merchello-border, #fecaca)));
      color: var(--merchello-error-text, var(--merchello-danger, var(--merchello-ink, #991b1b)));
    }

    .hp,
    .sr-only {
      position: absolute;
      width: 1px;
      height: 1px;
      padding: 0;
      margin: -1px;
      overflow: hidden;
      clip: rect(0, 0, 0, 0);
      white-space: nowrap;
      border: 0;
    }
  `;
}

defineCustomElement("merchello-back-in-stock", MerchelloBackInStockElement);

declare global {
  interface HTMLElementTagNameMap {
    "merchello-back-in-stock": MerchelloBackInStockElement;
  }
}
