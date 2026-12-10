import { LitElement, html, css, nothing } from "lit";
import { property, state } from "lit/decorators.js";
import {
  booleanAttrConverter,
  buildRequestInit,
  defineCustomElement,
  formatCurrencyFallback,
  resolveStoreKey,
} from "./widget-utils.js";

export interface GiftCardBalanceResult {
  isValid: boolean;
  maskedCode?: string | null;
  currentBalance?: number | null;
  currencyCode?: string | null;
  expirationDate?: string | null;
  errorMessage?: string | null;
}

export class MerchelloGiftCardBalanceElement extends LitElement {
  @property({ type: String, attribute: "api-base" })
  public apiBase = "/api/merchello/checkout/gift-cards";

  @property({ type: String })
  public heading = "Check Gift Card Balance";

  @property({ type: Boolean, attribute: "show-pin", converter: booleanAttrConverter })
  public showPin = true;

  @property({ type: Boolean, attribute: "require-pin", converter: booleanAttrConverter })
  public requirePin = false;

  @property({ type: String, attribute: "store-key" })
  public storeKey = "";

  @property({ type: String })
  public credentials: RequestCredentials = "same-origin";

  @state() private _code = "";
  @state() private _pin = "";
  @state() private _busy = false;
  @state() private _result: GiftCardBalanceResult | null = null;
  @state() private _errorMessage = "";

  public async checkBalance(e?: Event): Promise<GiftCardBalanceResult | null> {
    e?.preventDefault();
    const trimmedCode = this._code.trim();
    if (!trimmedCode || this._busy) return null;

    if (this.requirePin && !this._pin.trim()) {
      this._errorMessage = "Please enter your gift card PIN.";
      return null;
    }

    this._busy = true;
    this._errorMessage = "";
    this._result = null;

    try {
      const res = await fetch(
        `${this.apiBase.replace(/\/+$/, "")}/check-balance`,
        buildRequestInit(resolveStoreKey(this.storeKey), this.credentials, {
          method: "POST",
          headers: { "Content-Type": "application/json" },
          body: JSON.stringify({
            code: trimmedCode,
            pin: this._pin.trim() || null,
          }),
        }),
      );

      if (res.status === 429) {
        this._errorMessage = "Too many attempts. Please wait a minute and try again.";
        return null;
      }

      const data = (await res.json().catch(() => ({}))) as GiftCardBalanceResult & { error?: string };
      if (!res.ok) {
        this._errorMessage = data.error || data.errorMessage || "Unable to check gift card balance.";
        return null;
      }

      if (!data.isValid) {
        this._errorMessage = data.errorMessage || "Gift card not found or invalid.";
        return data;
      }

      this._result = data;
      return data;
    } catch {
      this._errorMessage = "Network error checking gift card balance.";
      return null;
    } finally {
      this._busy = false;
    }
  }

  override render() {
    return html`
      <section class="card" part="card">
        ${this.heading ? html`<h3 class="heading">${this.heading}</h3>` : nothing}
        <form class="form" part="form" @submit=${(e: Event) => void this.checkBalance(e)}>
          <div class="field">
            <label for="gc-code">Gift Card Code</label>
            <input
              id="gc-code"
              part="input"
              required
              autocomplete="off"
              placeholder="XXXX-XXXX-XXXX-XXXX"
              .value=${this._code}
              @input=${(e: Event) => (this._code = (e.target as HTMLInputElement).value)}
            />
          </div>

          ${this.showPin
            ? html`
                <div class="field">
                  <label for="gc-pin">PIN ${this.requirePin ? "" : "(optional)"}</label>
                  <input
                    id="gc-pin"
                    part="input"
                    type="password"
                    autocomplete="off"
                    ?required=${this.requirePin}
                    placeholder="Enter PIN if required"
                    .value=${this._pin}
                    @input=${(e: Event) => (this._pin = (e.target as HTMLInputElement).value)}
                  />
                </div>
              `
            : nothing}

          <button type="submit" class="btn" part="button" ?disabled=${this._busy}>
            ${this._busy ? "Checking..." : "Check Balance"}
          </button>
        </form>

        ${this._errorMessage
          ? html`<div class="banner error" part="error" role="alert">${this._errorMessage}</div>`
          : nothing}

        ${this._result?.isValid
          ? html`
              <div class="banner ok" part="result" role="status">
                <div class="balance-row">
                  <span>${this._result.maskedCode || "Gift Card"}</span>
                  <strong>
                    ${formatCurrencyFallback(this._result.currentBalance ?? 0, this._result.currencyCode)}
                  </strong>
                </div>
                ${this._result.expirationDate
                  ? html`<div class="expiry">Expires ${new Date(this._result.expirationDate).toLocaleDateString()}</div>`
                  : nothing}
              </div>
            `
          : nothing}
      </section>
    `;
  }

  static override readonly styles = css`
    :host {
      display: block;
      font-family: var(--merchello-font, system-ui, -apple-system, sans-serif);
      color: var(--merchello-ink, #111827);
    }
    .card {
      background: var(--merchello-bg, #ffffff);
      border: 1px solid var(--merchello-border, #e5e7eb);
      border-radius: var(--merchello-radius, 12px);
      padding: 20px;
      max-width: 460px;
    }
    .heading { margin: 0 0 14px; font-size: 1.05rem; }
    .form { display: grid; gap: 12px; }
    .field { display: grid; gap: 5px; }
    .field label { font-size: 0.84rem; font-weight: 600; }
    .field input {
      padding: 9px 11px;
      border: 1px solid var(--merchello-border, #d1d5db);
      border-radius: var(--merchello-radius, 8px);
      font: inherit;
      font-size: 0.92rem;
    }
    .btn {
      padding: 10px 16px;
      border: 0;
      border-radius: var(--merchello-radius, 8px);
      background: var(--merchello-accent, #111827);
      color: var(--merchello-accent-contrast, #ffffff);
      font: inherit;
      font-weight: 600;
      cursor: pointer;
    }
    .btn:disabled { opacity: 0.55; cursor: not-allowed; }
    .banner {
      margin-top: 14px;
      padding: 12px 14px;
      border-radius: 8px;
      font-size: 0.9rem;
    }
    .banner.error { background: #fef2f2; color: #991b1b; border: 1px solid #fecaca; }
    .banner.ok { background: #ecfdf5; color: #065f46; border: 1px solid #a7f3d0; }
    .balance-row { display: flex; justify-content: space-between; align-items: baseline; gap: 10px; }
    .expiry { margin-top: 4px; font-size: 0.8rem; opacity: 0.85; }
  `;
}

defineCustomElement("merchello-gift-card-balance", MerchelloGiftCardBalanceElement);

declare global {
  interface HTMLElementTagNameMap {
    "merchello-gift-card-balance": MerchelloGiftCardBalanceElement;
  }
}
