import { LitElement, html, css, nothing, type PropertyValues } from "lit";
import { property, state } from "lit/decorators.js";
import {
  MERCHELLO_EVENTS,
  booleanAttrConverter,
  buildRequestInit,
  createWidgetInstanceId,
  defineCustomElement,
  fetchWidgetLocalization,
  formatWidgetString,
  getMonogram,
  resolveProductUrl,
  resolveSafeImageUrl,
  resolveSafeUrl,
  resolveStoreKey,
  resolveWidgetCulture,
  resolveWidgetDirection,
  shouldFetchWidgetLocalization,
} from "./widget-utils.js";

export interface SearchProductSummary {
  id: string;
  defaultVariantId?: string | null;
  name: string;
  rootUrl?: string | null;
  sku?: string | null;
  imageUrl?: string | null;
  minPrice: number;
  maxPrice: number;
  formattedMinPrice?: string | null;
  formattedMaxPrice?: string | null;
  inStock: boolean;
  productTypeName?: string | null;
}

export class MerchelloProductSearchElement extends LitElement {
  @property({ type: String, attribute: "api-base" })
  public apiBase = "/api/merchello/storefront/catalog";

  @property({ type: String, attribute: "store-key" })
  public storeKey = "";

  @property({ type: String, attribute: "store-prefix" })
  public storePrefix = "";

  @property({ type: String })
  public placeholder = "Search products...";

  @property({ type: String, attribute: "results-url" })
  public resultsUrl = "";

  @property({ type: Number, attribute: "max-results" })
  public maxResults = 6;

  @property({ type: Number, attribute: "min-chars" })
  public minChars = 2;

  @property({ type: Number, attribute: "debounce-ms" })
  public debounceMs = 220;

  @property({ type: Boolean, attribute: "show-suggestions", converter: booleanAttrConverter })
  public showSuggestions = true;

  @property({ type: String })
  public credentials: RequestCredentials = "same-origin";

  @property({ type: String })
  public culture = "";

  @state() private _query = "";
  @state() private _open = false;
  @state() private _loading = false;
  @state() private _results: SearchProductSummary[] = [];
  @state() private _suggestions: string[] = [];
  @state() private _totalCount = 0;
  @state() private _activeIndex = -1;
  @state() private _errorMessage = "";
  @state() private _strings: Record<string, string> = {};
  @state() private _dir: "ltr" | "rtl" = "ltr";

  private readonly _instanceId = createWidgetInstanceId("merchello-search");
  private readonly _listboxId = `${this._instanceId}-listbox`;
  private _debounceTimer: ReturnType<typeof setTimeout> | null = null;
  private _abortController: AbortController | null = null;
  private _localeRefreshScheduled = false;
  private _localeRefreshToken = 0;

  private _optionId(index: number): string {
    return `${this._instanceId}-option-${index}`;
  }

  private readonly _onDocumentClick = (e: MouseEvent): void => {
    if (!this._open) return;
    if (!e.composedPath().includes(this)) {
      this._open = false;
      this._activeIndex = -1;
    }
  };

  private readonly _onLocaleChanged = (): void => {
    if (this._query.trim().length < this.minChars || !this._open || this._localeRefreshScheduled) {
      return;
    }
    this._localeRefreshScheduled = true;
    const token = ++this._localeRefreshToken;
    queueMicrotask(() => {
      if (token !== this._localeRefreshToken) return;
      this._localeRefreshScheduled = false;
      if (this.isConnected && this._open && this._query.trim().length >= this.minChars) {
        void this.search(this._query);
      }
    });
  };

  override connectedCallback(): void {
    super.connectedCallback();
    document.addEventListener("click", this._onDocumentClick);
    window.addEventListener(MERCHELLO_EVENTS.COUNTRY_CHANGED, this._onLocaleChanged);
    window.addEventListener(MERCHELLO_EVENTS.CURRENCY_CHANGED, this._onLocaleChanged);
    void this._loadLocalization();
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
    window.removeEventListener(MERCHELLO_EVENTS.COUNTRY_CHANGED, this._onLocaleChanged);
    window.removeEventListener(MERCHELLO_EVENTS.CURRENCY_CHANGED, this._onLocaleChanged);
    if (this._debounceTimer) {
      clearTimeout(this._debounceTimer);
      this._debounceTimer = null;
    }
    this._localeRefreshScheduled = false;
    this._localeRefreshToken += 1;
    this._abortController?.abort();
  }

  private _handleInput(value: string): void {
    this._query = value;
    this._activeIndex = -1;
    const trimmed = value.trim();

    if (this._debounceTimer) {
      clearTimeout(this._debounceTimer);
      this._debounceTimer = null;
    }

    if (trimmed.length < this.minChars) {
      this._abortController?.abort();
      this._results = [];
      this._suggestions = [];
      this._totalCount = 0;
      this._errorMessage = "";
      this._loading = false;
      this._open = false;
      return;
    }

    this._open = true;
    this._loading = true;
    this._errorMessage = "";
    this._debounceTimer = setTimeout(() => {
      this._debounceTimer = null;
      void this.search(trimmed);
    }, Math.max(0, this.debounceMs));
  }

  public async search(queryText: string): Promise<void> {
    if (this._debounceTimer) {
      clearTimeout(this._debounceTimer);
      this._debounceTimer = null;
    }
    this._localeRefreshScheduled = false;
    this._localeRefreshToken += 1;
    const trimmed = queryText.trim();
    if (trimmed.length < this.minChars) return;

    this._abortController?.abort();
    const controller = new AbortController();
    this._abortController = controller;

    this._loading = true;
    this._errorMessage = "";
    this._open = true;

    const base = this.apiBase.replace(/\/+$/, "");
    const storeKey = resolveStoreKey(this.storeKey);
    const pageSize = Math.min(24, Math.max(1, this.maxResults || 6));

    const culture = resolveWidgetCulture(this.culture);
    const cultureParam = culture ? `&culture=${encodeURIComponent(culture)}` : "";

    try {
      const searchUrl = `${base}/search?q=${encodeURIComponent(trimmed)}&page=1&pageSize=${pageSize}${cultureParam}`;
      const requests: Array<Promise<Response>> = [
        fetch(searchUrl, buildRequestInit(storeKey, this.credentials, { signal: controller.signal })),
      ];
      if (this.showSuggestions) {
        const suggestUrl = `${base}/search/suggest?q=${encodeURIComponent(trimmed)}&maxResults=5${cultureParam}`;
        requests.push(
          fetch(suggestUrl, buildRequestInit(storeKey, this.credentials, { signal: controller.signal })),
        );
      }

      const [searchRes, suggestRes] = await Promise.all(requests);
      if (controller.signal.aborted) return;

      if (!searchRes.ok) {
        this._errorMessage = searchRes.status === 429
          ? this._t("widget.tooManySearchRequests", "Too many search requests. Please pause a moment.")
          : this._t("widget.unableToSearch", "Unable to search products right now.");
        this._results = [];
        this._totalCount = 0;
      } else {
        const data = (await searchRes.json()) as {
          items?: SearchProductSummary[];
          totalCount?: number;
        };
        this._results = data.items ?? [];
        this._totalCount = data.totalCount ?? this._results.length;
      }

      if (suggestRes && suggestRes.ok) {
        const suggestions = (await suggestRes.json()) as string[];
        this._suggestions = Array.isArray(suggestions)
          ? suggestions.filter((s) => s.trim().toLowerCase() !== trimmed.toLowerCase()).slice(0, 5)
          : [];
      } else {
        this._suggestions = [];
      }
    } catch (err) {
      if (err instanceof DOMException && err.name === "AbortError") {
        return;
      }
      this._errorMessage = this._t("widget.networkErrorSearch", "Network error searching catalog.");
      this._results = [];
    } finally {
      if (this._abortController === controller) {
        this._loading = false;
      }
    }
  }

  private _clear(): void {
    if (this._debounceTimer) {
      clearTimeout(this._debounceTimer);
      this._debounceTimer = null;
    }
    this._abortController?.abort();
    this._query = "";
    this._results = [];
    this._suggestions = [];
    this._totalCount = 0;
    this._errorMessage = "";
    this._loading = false;
    this._open = false;
    this._activeIndex = -1;
  }

  private _applySuggestion(term: string): void {
    this._query = term;
    this._activeIndex = -1;
    void this.search(term);
  }

  private _handleSubmit(e: Event): void {
    e.preventDefault();
    const trimmed = this._query.trim();
    if (!trimmed) return;

    if (this._activeIndex >= 0 && this._activeIndex < this._results.length) {
      const target = resolveProductUrl(this._results[this._activeIndex].rootUrl, this.storePrefix);
      if (target) {
        window.location.assign(target);
        return;
      }
    }

    const safeResultsUrl = resolveSafeUrl(this.resultsUrl, true);
    if (safeResultsUrl) {
      const sep = safeResultsUrl.includes("?") ? "&" : "?";
      window.location.assign(`${safeResultsUrl}${sep}q=${encodeURIComponent(trimmed)}`);
      return;
    }

    void this.search(trimmed);
  }

  private _handleKeyDown(e: KeyboardEvent): void {
    if (e.key === "Escape") {
      this._open = false;
      this._activeIndex = -1;
      return;
    }

    if (!this._open || this._results.length === 0) return;

    if (e.key === "ArrowDown") {
      e.preventDefault();
      this._activeIndex = (this._activeIndex + 1) % this._results.length;
    } else if (e.key === "ArrowUp") {
      e.preventDefault();
      this._activeIndex = this._activeIndex <= 0 ? this._results.length - 1 : this._activeIndex - 1;
    }
  }

  private _formatPriceLabel(item: SearchProductSummary): string {
    if (item.formattedMinPrice && item.formattedMaxPrice && item.minPrice !== item.maxPrice) {
      return `${item.formattedMinPrice} – ${item.formattedMaxPrice}`;
    }
    return item.formattedMinPrice || "";
  }

  override render() {
    const safeResultsUrl = resolveSafeUrl(this.resultsUrl, true);
    const resolvedPlaceholder = this.hasAttribute("placeholder")
      ? this.placeholder
      : this._t("widget.searchPlaceholder", this.placeholder);

    return html`
      <div class="search-wrap" dir=${this._dir}>
        <form class="search-form" part="form" role="search" @submit=${(e: Event) => this._handleSubmit(e)}>
          <svg class="search-icon" width="16" height="16" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" aria-hidden="true">
            <circle cx="11" cy="11" r="7" />
            <path stroke-linecap="round" d="m20 20-3.5-3.5" />
          </svg>
          <input
            type="search"
            class="search-input"
            part="input"
            autocomplete="off"
            role="combobox"
            aria-autocomplete="list"
            aria-expanded=${this._open ? "true" : "false"}
            aria-controls=${this._open && this._results.length > 0 ? this._listboxId : nothing}
            aria-activedescendant=${this._open && this._activeIndex >= 0 && this._activeIndex < this._results.length
              ? this._optionId(this._activeIndex)
              : nothing}
            aria-label=${resolvedPlaceholder}
            placeholder=${resolvedPlaceholder}
            .value=${this._query}
            @input=${(e: Event) => this._handleInput((e.target as HTMLInputElement).value)}
            @focus=${() => {
              if (this._query.trim().length >= this.minChars && (this._results.length > 0 || this._suggestions.length > 0)) {
                this._open = true;
              }
            }}
            @keydown=${(e: KeyboardEvent) => this._handleKeyDown(e)}
          />
          ${this._query
            ? html`
                <button
                  type="button"
                  class="clear-btn"
                  part="clear-button"
                  aria-label=${this._t("widget.clearSearch", "Clear search")}
                  @click=${() => this._clear()}
                >
                  ×
                </button>
              `
            : nothing}
        </form>

        ${this._open
          ? html`
              <div class="dropdown" part="dropdown" role="region" aria-label=${this._t("widget.searchResultsAria", "Search results")}>
                ${this._loading
                  ? html`<div class="status">${this._t("widget.searching", "Searching...")}</div>`
                  : this._errorMessage
                    ? html`<div class="status error" role="alert">${this._errorMessage}</div>`
                    : html`
                        ${this._suggestions.length > 0
                          ? html`
                              <div class="suggestions" part="suggestions">
                                ${this._suggestions.map(
                                  (term) => html`
                                    <button
                                      type="button"
                                      class="suggestion-chip"
                                      @click=${() => this._applySuggestion(term)}
                                    >
                                      ${term}
                                    </button>
                                  `,
                                )}
                              </div>
                            `
                          : nothing}

                        ${this._results.length === 0
                          ? html`<div class="status" part="empty">${this._t("widget.noProductsFoundFor", 'No products found for "{0}".', this._query.trim())}</div>`
                          : html`
                              <ul id=${this._listboxId} class="results" part="results" role="listbox">
                                ${this._results.map((item, idx) => {
                                  const href = resolveProductUrl(item.rootUrl, this.storePrefix);
                                  const img = resolveSafeImageUrl(item.imageUrl);
                                  const priceLabel = this._formatPriceLabel(item);
                                  const isActive = idx === this._activeIndex;

                                  const content = html`
                                    <div class="thumb">
                                      ${img
                                        ? html`<img src=${img} alt=${item.name} loading="lazy" />`
                                        : html`<span class="monogram" aria-hidden="true">${getMonogram(item.name)}</span>`}
                                    </div>
                                    <div class="info">
                                      <div class="name">${item.name}</div>
                                      <div class="meta">
                                        ${item.productTypeName ? html`<span>${item.productTypeName}</span>` : nothing}
                                        ${!item.inStock ? html`<span class="out">${this._t("widget.outOfStock", "Out of stock")}</span>` : nothing}
                                      </div>
                                    </div>
                                    <div class="price">${priceLabel}</div>
                                  `;

                                  return html`
                                    <li id=${this._optionId(idx)} role="option" aria-selected=${isActive ? "true" : "false"}>
                                      ${href
                                        ? html`<a class="item ${isActive ? "is-active" : ""}" part="item" href=${href}>${content}</a>`
                                        : html`<div class="item ${isActive ? "is-active" : ""}" part="item">${content}</div>`}
                                    </li>
                                  `;
                                })}
                              </ul>
                              ${safeResultsUrl && this._totalCount > this._results.length
                                ? html`
                                    <a
                                      class="view-all"
                                      href="${safeResultsUrl}${safeResultsUrl.includes("?") ? "&" : "?"}q=${encodeURIComponent(this._query.trim())}"
                                    >
                                      ${this._t("widget.viewAllResults", "View all {0} results →", this._totalCount)}
                                    </a>
                                  `
                                : nothing}
                            `}
                      `}
              </div>
            `
          : nothing}
      </div>
    `;
  }

  static override readonly styles = css`
    :host {
      display: block;
      position: relative;
      font-family: var(--merchello-font, system-ui, -apple-system, sans-serif);
      color: var(--merchello-ink, #111827);
    }
    .search-wrap { position: relative; width: 100%; }
    .search-form {
      position: relative;
      display: flex;
      align-items: center;
      background: var(--merchello-bg, #ffffff);
      border: 1px solid var(--merchello-border, #d1d5db);
      border-radius: var(--merchello-radius-pill, 999px);
      padding: 0 12px;
      transition: border-color 150ms ease, box-shadow 150ms ease;
    }
    .search-form:focus-within {
      border-color: var(--merchello-accent, #111827);
      box-shadow: 0 0 0 3px rgba(17, 24, 39, 0.1);
    }
    .search-icon { color: var(--merchello-muted, #6b7280); flex-shrink: 0; }
    .search-input {
      width: 100%;
      border: 0;
      outline: none;
      background: transparent;
      color: inherit;
      font: inherit;
      font-size: 0.9rem;
      padding: 8px 8px;
    }
    .search-input::-webkit-search-cancel-button { -webkit-appearance: none; }
    .clear-btn {
      border: 0;
      background: transparent;
      color: var(--merchello-muted, #6b7280);
      font-size: 1.2rem;
      line-height: 1;
      padding: 2px 4px;
      cursor: pointer;
    }
    .dropdown {
      position: absolute;
      top: calc(100% + 6px);
      left: var(--merchello-search-dropdown-left, 0);
      right: var(--merchello-search-dropdown-right, auto);
      width: max(100%, min(340px, 90vw));
      max-width: 90vw;
      background: var(--merchello-bg, #ffffff);
      border: 1px solid var(--merchello-border, #e5e7eb);
      border-radius: var(--merchello-radius, 12px);
      box-shadow: 0 16px 36px rgba(0, 0, 0, 0.14);
      z-index: 2100;
      overflow: hidden;
    }
    .suggestions {
      display: flex;
      flex-wrap: wrap;
      gap: 6px;
      padding: 10px 12px;
      border-bottom: 1px solid var(--merchello-border-subtle, #f3f4f6);
    }
    .suggestion-chip {
      border: 1px solid var(--merchello-border, #e5e7eb);
      background: var(--merchello-surface-subtle, #f9fafb);
      color: inherit;
      border-radius: 999px;
      padding: 4px 10px;
      font: inherit;
      font-size: 0.78rem;
      cursor: pointer;
    }
    .suggestion-chip:hover { border-color: var(--merchello-accent, #111827); }
    .results { list-style: none; margin: 0; padding: 6px; display: grid; gap: 2px; max-height: 360px; overflow-y: auto; }
    .item {
      display: flex;
      align-items: center;
      gap: 10px;
      padding: 8px;
      border-radius: 8px;
      text-decoration: none;
      color: inherit;
    }
    .item:hover, .item.is-active { background: var(--merchello-surface-subtle, #f3f4f6); }
    .thumb {
      width: 44px;
      height: 44px;
      border-radius: 6px;
      overflow: hidden;
      background: var(--merchello-surface-subtle, #f3f4f6);
      display: flex;
      align-items: center;
      justify-content: center;
      flex-shrink: 0;
    }
    .thumb img { width: 100%; height: 100%; object-fit: cover; display: block; }
    .monogram { font-size: 0.78rem; font-weight: 700; color: var(--merchello-muted, #6b7280); }
    .info { flex: 1; min-width: 0; }
    .name { font-weight: 600; font-size: 0.88rem; white-space: nowrap; overflow: hidden; text-overflow: ellipsis; }
    .meta { display: flex; gap: 8px; font-size: 0.76rem; color: var(--merchello-muted, #6b7280); }
    .out { color: var(--merchello-danger, #b91c1c); }
    .price { font-weight: 600; font-size: 0.86rem; white-space: nowrap; }
    .status { padding: 14px; text-align: center; font-size: 0.88rem; color: var(--merchello-muted, #6b7280); }
    .status.error { color: var(--merchello-danger, #b91c1c); }
    .view-all {
      display: block;
      text-align: center;
      padding: 10px 12px;
      border-top: 1px solid var(--merchello-border-subtle, #f3f4f6);
      font-size: 0.84rem;
      font-weight: 600;
      color: var(--merchello-accent, #111827);
      text-decoration: none;
    }
    .view-all:hover { background: var(--merchello-surface-subtle, #f9fafb); }
  `;
}

defineCustomElement("merchello-product-search", MerchelloProductSearchElement);

declare global {
  interface HTMLElementTagNameMap {
    "merchello-product-search": MerchelloProductSearchElement;
  }
}
