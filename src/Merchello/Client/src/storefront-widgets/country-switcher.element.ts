import { LitElement, html, css, nothing, type PropertyValues } from "lit";
import { customElement, property, state } from "lit/decorators.js";
import {
  MERCHELLO_EVENTS,
  booleanAttrConverter,
  buildRequestInit,
  dispatchMerchelloEvent,
  fetchWidgetLocalization,
  formatWidgetString,
  resolveStoreKey,
  resolveWidgetDirection,
  shouldFetchWidgetLocalization,
} from "./widget-utils.js";

export interface SwitcherCountry {
  code: string;
  name: string;
}

export interface SwitcherCurrency {
  currencyCode: string;
  currencySymbol: string;
  decimalPlaces: number;
}

@customElement("merchello-country-switcher")
export class MerchelloCountrySwitcherElement extends LitElement {
  @property({ type: String, attribute: "api-base" })
  public apiBase = "/api/merchello/storefront";

  @property({ type: String, attribute: "store-key" })
  public storeKey = "";

  @property({ type: Boolean, attribute: "reload-on-change", converter: booleanAttrConverter })
  public reloadOnChange = false;

  @property({ type: Boolean, converter: booleanAttrConverter })
  public compact = false;

  @property({ type: String })
  public appearance: "default" | "subtle" | "dark" = "default";

  @property({ type: String })
  public credentials: RequestCredentials = "same-origin";

  @property({ type: String })
  public culture = "";

  @state() private _countries: SwitcherCountry[] = [];
  @state() private _currentCode = "";
  @state() private _currentName = "";
  @state() private _currencyCode = "";
  @state() private _currencySymbol = "";
  @state() private _open = false;
  @state() private _loading = false;
  @state() private _errorMessage = "";
  @state() private _strings: Record<string, string> = {};
  @state() private _dir: "ltr" | "rtl" = "ltr";

  private readonly _onDocumentClick = (e: MouseEvent): void => {
    if (!this._open) return;
    const path = e.composedPath();
    if (!path.includes(this)) {
      this._open = false;
    }
  };

  private readonly _onKeyDown = (e: KeyboardEvent): void => {
    if (e.key === "Escape" && this._open) {
      this._open = false;
    }
  };

  private readonly _onExternalCountryChanged = (e: Event): void => {
    const customEvent = e as CustomEvent<{ source?: string }>;
    if (customEvent.detail?.source === "country-switcher") {
      return;
    }
    void this.refresh();
  };

  override connectedCallback(): void {
    super.connectedCallback();
    document.addEventListener("click", this._onDocumentClick);
    window.addEventListener("keydown", this._onKeyDown);
    window.addEventListener(MERCHELLO_EVENTS.COUNTRY_CHANGED, this._onExternalCountryChanged);
    void this._loadLocalization();
    void this.refresh();
  }

  protected override updated(changed: PropertyValues): void {
    super.updated(changed);
    if (changed.has("culture")) {
      void this._loadLocalization();
    }
  }

  private async _loadLocalization(): Promise<void> {
    this._dir = resolveWidgetDirection(this.culture);
    if (!shouldFetchWidgetLocalization(this.culture)) return;
    const res = await fetchWidgetLocalization(this.apiBase, this.culture, resolveStoreKey(this.storeKey), this.credentials);
    if (res) {
      this._strings = res.strings;
      this._dir = res.direction;
    }
  }

  private _t(key: string, fallback: string, ...args: Array<string | number>): string {
    return formatWidgetString(this._strings, key, fallback, ...args);
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    document.removeEventListener("click", this._onDocumentClick);
    window.removeEventListener("keydown", this._onKeyDown);
    window.removeEventListener(MERCHELLO_EVENTS.COUNTRY_CHANGED, this._onExternalCountryChanged);
  }

  public async refresh(): Promise<void> {
    this._loading = true;
    this._errorMessage = "";
    try {
      const res = await fetch(
        `${this.apiBase.replace(/\/+$/, "")}/shipping/countries`,
        buildRequestInit(resolveStoreKey(this.storeKey), this.credentials),
      );
      if (!res.ok) return;
      const data = (await res.json()) as {
        countries?: SwitcherCountry[];
        current?: SwitcherCountry;
        currency?: SwitcherCurrency;
      };
      this._countries = data.countries ?? [];
      this._currentCode = data.current?.code ?? "";
      this._currentName = data.current?.name ?? "";
      this._currencyCode = data.currency?.currencyCode ?? "";
      this._currencySymbol = data.currency?.currencySymbol ?? "";
    } catch {
      // Silent initial load failure
    } finally {
      this._loading = false;
    }
  }

  public async selectCountry(countryCode: string): Promise<boolean> {
    const trimmed = countryCode.trim().toUpperCase();
    if (!trimmed || trimmed === this._currentCode.toUpperCase() || this._loading) {
      this._open = false;
      return false;
    }

    this._loading = true;
    this._errorMessage = "";
    try {
      const res = await fetch(
        `${this.apiBase.replace(/\/+$/, "")}/shipping/country`,
        buildRequestInit(resolveStoreKey(this.storeKey), this.credentials, {
          method: "POST",
          headers: { "Content-Type": "application/json" },
          body: JSON.stringify({ countryCode: trimmed }),
        }),
      );
      const data = (await res.json().catch(() => ({}))) as {
        countryCode?: string;
        countryName?: string;
        currencyCode?: string;
        currencySymbol?: string;
        message?: string;
      };
      if (!res.ok) {
        this._errorMessage = data.message || this._t("widget.unableToUpdateCountry", "Unable to update shipping country.");
        return false;
      }

      this._currentCode = data.countryCode ?? trimmed;
      this._currentName = data.countryName ?? this._countries.find((c) => c.code === trimmed)?.name ?? trimmed;
      this._currencyCode = data.currencyCode ?? this._currencyCode;
      this._currencySymbol = data.currencySymbol ?? this._currencySymbol;
      this._open = false;

      dispatchMerchelloEvent(MERCHELLO_EVENTS.COUNTRY_CHANGED, {
        source: "country-switcher",
        countryCode: this._currentCode,
        countryName: this._currentName,
        currencyCode: this._currencyCode,
        currencySymbol: this._currencySymbol,
      });
      dispatchMerchelloEvent(MERCHELLO_EVENTS.CURRENCY_CHANGED, {
        source: "country-switcher",
        currencyCode: this._currencyCode,
        currencySymbol: this._currencySymbol,
      });
      dispatchMerchelloEvent(MERCHELLO_EVENTS.CART_UPDATED, {
        source: "country-switcher",
      });

      if (this.reloadOnChange) {
        window.location.reload();
      }
      return true;
    } catch {
      this._errorMessage = this._t("widget.networkErrorUpdateCountry", "Network error updating shipping country.");
      return false;
    } finally {
      this._loading = false;
    }
  }

  override render() {
    const selectCountryText = this._t("widget.selectCountry", "Select country");
    const labelText = this.compact
      ? `${this._currentCode || this._t("widget.region", "Region")}${this._currencySymbol ? ` · ${this._currencySymbol}` : ""}`
      : `${this._currentName || selectCountryText}${this._currencyCode ? ` (${this._currencyCode})` : ""}`;
    const ariaLabel = this._currencyCode
      ? this._t(
          "widget.shippingCountryAndCurrencyAria",
          "Shipping country: {0}, currency {1}",
          this._currentName || selectCountryText,
          this._currencyCode,
        )
      : this._t("widget.shippingCountryAria", "Shipping country: {0}", this._currentName || selectCountryText);

    return html`
      <div class="wrapper appearance-${this.appearance}" dir=${this._dir}>
        <button
          type="button"
          class="trigger"
          part="trigger"
          ?disabled=${this._loading && this._countries.length === 0}
          aria-haspopup="listbox"
          aria-expanded=${this._open ? "true" : "false"}
          aria-label=${ariaLabel}
          @click=${() => (this._open = !this._open)}
        >
          <svg class="globe" width="15" height="15" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" aria-hidden="true">
            <circle cx="12" cy="12" r="9.5" />
            <path d="M2.5 12h19M12 2.5a14.5 14.5 0 0 1 0 19M12 2.5a14.5 14.5 0 0 0 0 19" />
          </svg>
          <span class="label" part="label">${labelText}</span>
          <svg class="chevron ${this._open ? "is-open" : ""}" width="12" height="12" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2.2" aria-hidden="true">
            <path stroke-linecap="round" stroke-linejoin="round" d="m6 9 6 6 6-6" />
          </svg>
        </button>

        ${this._open
          ? html`
              <div class="menu" part="menu" role="listbox" aria-label=${this._t("widget.shippingCountryAndCurrency", "Shipping Country & Currency")}>
                <div class="menu-header">${this._t("widget.shippingCountryAndCurrency", "Shipping Country & Currency")}</div>
                ${this._errorMessage ? html`<div class="error" role="alert">${this._errorMessage}</div>` : nothing}
                ${this._countries.length === 0
                  ? html`<div class="empty">${this._t("widget.noShippingCountries", "No shipping countries configured.")}</div>`
                  : html`
                      <ul class="list">
                        ${this._countries.map((country) => {
                          const isCurrent = country.code.toUpperCase() === this._currentCode.toUpperCase();
                          return html`
                            <li>
                              <button
                                type="button"
                                role="option"
                                part="option"
                                class="option ${isCurrent ? "is-active" : ""}"
                                aria-selected=${isCurrent ? "true" : "false"}
                                ?disabled=${this._loading}
                                @click=${() => void this.selectCountry(country.code)}
                              >
                                <span>${country.name}</span>
                                <span class="code">${country.code}</span>
                              </button>
                            </li>
                          `;
                        })}
                      </ul>
                    `}
              </div>
            `
          : nothing}
      </div>
    `;
  }

  static override readonly styles = css`
    :host {
      display: inline-block;
      position: relative;
      font-family: var(--merchello-font, system-ui, -apple-system, sans-serif);
    }
    .wrapper { position: relative; display: inline-block; }
    .trigger {
      display: inline-flex;
      align-items: center;
      gap: 6px;
      padding: 6px 11px;
      border-radius: var(--merchello-radius, 8px);
      border: 1px solid var(--merchello-border, #d1d5db);
      background: var(--merchello-bg, #ffffff);
      color: var(--merchello-ink, #111827);
      font: inherit;
      font-size: 0.85rem;
      font-weight: 500;
      cursor: pointer;
      white-space: nowrap;
      transition: background-color 150ms ease, border-color 150ms ease;
    }
    .appearance-subtle .trigger {
      border-color: transparent;
      background: transparent;
    }
    .appearance-subtle .trigger:hover {
      background: rgba(17, 24, 39, 0.06);
    }
    .appearance-dark .trigger {
      border-color: transparent;
      background: transparent;
      color: #ffffff;
      font-size: 0.78rem;
      padding: 4px 8px;
    }
    .appearance-dark .trigger:hover {
      background: rgba(255, 255, 255, 0.14);
    }
    .globe, .chevron { flex-shrink: 0; }
    .chevron { transition: transform 150ms ease; }
    .chevron.is-open { transform: rotate(180deg); }
    .menu {
      position: absolute;
      inset-block-start: calc(100% + 6px);
      inset-inline-end: 0;
      min-width: 240px;
      max-height: 320px;
      overflow-y: auto;
      background: var(--merchello-bg, #ffffff);
      color: var(--merchello-ink, #111827);
      border: 1px solid var(--merchello-border, #e5e7eb);
      border-radius: var(--merchello-radius, 10px);
      box-shadow: 0 12px 32px rgba(0, 0, 0, 0.14);
      z-index: 2000;
      padding: 6px 0;
    }
    .menu-header {
      padding: 8px 14px 6px;
      font-size: 0.72rem;
      font-weight: 700;
      text-transform: uppercase;
      letter-spacing: 0.05em;
      color: var(--merchello-muted, #6b7280);
    }
    .list { list-style: none; margin: 0; padding: 0; }
    .option {
      width: 100%;
      display: flex;
      justify-content: space-between;
      align-items: center;
      gap: 12px;
      padding: 8px 14px;
      border: 0;
      background: transparent;
      color: inherit;
      font: inherit;
      font-size: 0.88rem;
      text-align: start;
      cursor: pointer;
    }
    .option:hover { background: var(--merchello-surface-subtle, #f3f4f6); }
    .option.is-active {
      background: var(--merchello-accent, #111827);
      color: var(--merchello-accent-contrast, #ffffff);
      font-weight: 600;
    }
    .code { opacity: 0.7; font-size: 0.78rem; }
    .empty, .error { padding: 8px 14px; font-size: 0.84rem; color: var(--merchello-muted, #6b7280); }
    .error { color: var(--merchello-danger, #b91c1c); }
  `;
}

declare global {
  interface HTMLElementTagNameMap {
    "merchello-country-switcher": MerchelloCountrySwitcherElement;
  }
}
