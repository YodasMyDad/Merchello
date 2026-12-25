import { LitElement, html, css, nothing, svg } from "lit";
import { property, state } from "lit/decorators.js";
import type { StoreReviewCarouselDto } from "./review-types.js";
import {
  buildRequestInit,
  defineCustomElement,
  fetchWidgetLocalization,
  formatWidgetString,
  resolveProductUrl,
  resolveSafeImageUrl,
  resolveStoreKey,
  resolveWidgetCulture,
  resolveWidgetDirection,
  shouldFetchWidgetLocalization,
} from "./widget-utils.js";

/**
 * Drop-in Storewide Verified Reviews Carousel / Showcase widget for homepages and landing pages.
 * Usage: `<merchello-reviews-carousel count="6" min-rating="4"></merchello-reviews-carousel>`
 */
export class MerchelloReviewsCarouselElement extends LitElement {
  @property({ type: String, attribute: "api-base" })
  apiBase = "/api/merchello/storefront/reviews";

  @property({ type: Number })
  count = 6;

  @property({ type: Number, attribute: "min-rating" })
  minRating = 4;

  @property({ type: String })
  heading = "";

  @property({ type: String, attribute: "store-key" })
  storeKey = "";

  @property({ type: String, attribute: "store-prefix" })
  storePrefix = "";

  @property({ type: String })
  culture = "";

  @property({ type: String })
  credentials: RequestCredentials = "same-origin";

  @state() private _data: StoreReviewCarouselDto | null = null;
  @state() private _isLoading = false;
  @state() private _strings: Record<string, string> = {};
  @state() private _dir: "ltr" | "rtl" = "ltr";

  private _loadSeq = 0;

  static override readonly styles = css`
    :host {
      display: block;
      font-family: var(--merchello-font, system-ui, -apple-system, sans-serif);
      color: var(--merchello-ink, #111827);
    }

    .header {
      display: flex;
      flex-wrap: wrap;
      align-items: baseline;
      justify-content: space-between;
      gap: 0.75rem;
      margin-bottom: 1.25rem;
    }

    .heading {
      margin: 0;
      font-size: 1.4rem;
      font-weight: 700;
    }

    .summary-pill {
      display: inline-flex;
      align-items: center;
      gap: 0.45rem;
      font-size: 0.9rem;
      color: var(--merchello-muted, #6b7280);
    }

    .summary-score {
      font-weight: 700;
      color: var(--merchello-ink, #111827);
      font-variant-numeric: tabular-nums;
    }

    .stars {
      display: inline-flex;
      align-items: center;
      gap: 2px;
      color: var(--merchello-star-color, #f59e0b);
    }

    .star-empty {
      color: var(--merchello-star-empty, #d1d5db);
    }

    .grid {
      display: grid;
      grid-template-columns: repeat(auto-fill, minmax(280px, 1fr));
      gap: var(--merchello-grid-gap, 1.25rem);
    }

    .card {
      display: flex;
      flex-direction: column;
      gap: 0.65rem;
      background: var(--merchello-bg, #ffffff);
      border: 1px solid var(--merchello-border, #e5e7eb);
      border-radius: var(--merchello-radius, 12px);
      padding: 1.25rem;
    }

    .card-top {
      display: flex;
      align-items: center;
      justify-content: space-between;
      gap: 0.5rem;
    }

    .verified {
      font-size: 0.74rem;
      font-weight: 600;
      color: var(--merchello-success, #0f6d43);
    }

    .card-title {
      margin: 0;
      font-size: 0.98rem;
      font-weight: 600;
    }

    .card-body {
      margin: 0;
      font-size: 0.9rem;
      color: var(--merchello-ink, #111827);
      flex: 1;
      display: -webkit-box;
      -webkit-line-clamp: 4;
      -webkit-box-orient: vertical;
      overflow: hidden;
    }

    .card-author {
      font-size: 0.82rem;
      color: var(--merchello-muted, #6b7280);
    }

    .card-product {
      display: flex;
      align-items: center;
      gap: 0.6rem;
      padding-top: 0.75rem;
      border-top: 1px solid var(--merchello-border-subtle, #f3f4f6);
      text-decoration: none;
      color: var(--merchello-ink, #111827);
      font-size: 0.85rem;
      font-weight: 600;
    }

    .card-product:hover {
      text-decoration: underline;
    }

    .card-product:focus-visible {
      outline: 2px solid var(--merchello-accent, #111827);
      outline-offset: 2px;
      border-radius: 4px;
    }

    .card-product img {
      width: 36px;
      height: 36px;
      border-radius: 6px;
      object-fit: cover;
      border: 1px solid var(--merchello-border, #e5e7eb);
    }
  `;

  override connectedCallback(): void {
    super.connectedCallback();
    this._dir = resolveWidgetDirection(this.culture);
  }

  /** The first update reports every property as changed, so this also loads the data the first time. */
  override updated(changed: Map<PropertyKey, unknown>): void {
    if (changed.has("culture")) {
      this._dir = resolveWidgetDirection(this.culture);
      void this._loadLocalization();
    }
    if (
      changed.has("apiBase") ||
      changed.has("count") ||
      changed.has("minRating") ||
      changed.has("storeKey")
    ) {
      void this._loadData();
    }
  }

  private _t(key: string, fallback: string, ...args: Array<string | number>): string {
    return formatWidgetString(this._strings, key, fallback, ...args);
  }

  private async _loadLocalization(): Promise<void> {
    if (!shouldFetchWidgetLocalization(this.culture)) return;
    const loc = await fetchWidgetLocalization(
      this.apiBase,
      this.culture,
      resolveStoreKey(this.storeKey),
      this.credentials,
    );
    if (loc) {
      this._strings = loc.strings;
      this._dir = loc.direction;
    }
  }

  private async _loadData(): Promise<void> {
    const seq = ++this._loadSeq;
    this._isLoading = true;
    try {
      const base = this.apiBase.replace(/\/+$/, "");
      const take = Math.max(1, Math.min(24, this.count || 6));
      const min = Math.max(1, Math.min(5, this.minRating || 4));
      const res = await fetch(
        `${base}/store?count=${take}&minRating=${min}`,
        buildRequestInit(resolveStoreKey(this.storeKey), this.credentials),
      );
      if (seq !== this._loadSeq) return;
      if (!res.ok) {
        this._data = null;
        return;
      }
      this._data = (await res.json()) as StoreReviewCarouselDto;
    } catch {
      if (seq === this._loadSeq) {
        this._data = null;
      }
    } finally {
      if (seq === this._loadSeq) {
        this._isLoading = false;
      }
    }
  }

  private _formatScore(value: number): string {
    const locale = resolveWidgetCulture(this.culture) || undefined;
    try {
      return new Intl.NumberFormat(locale, {
        minimumFractionDigits: 1,
        maximumFractionDigits: 1,
      }).format(value);
    } catch {
      return String(Math.round(value * 10) / 10);
    }
  }

  private _renderStars(rating: number, size = 15): unknown {
    return html`
      <span class="stars" aria-hidden="true">
        ${[1, 2, 3, 4, 5].map((n) => {
          const filled = rating >= n - 0.25;
          return svg`<svg width="${size}" height="${size}" viewBox="0 0 20 20" class="${filled ? "star-filled" : "star-empty"}" fill="currentColor"><path d="M10 1.5l2.63 5.33 5.88.86-4.26 4.15 1 5.86L10 14.93l-5.25 2.77 1-5.86L1.49 7.69l5.88-.86L10 1.5z"/></svg>`;
        })}
      </span>
    `;
  }

  override render(): unknown {
    if (this._isLoading || !this._data || !Array.isArray(this._data.reviews) || this._data.reviews.length === 0) {
      return nothing;
    }

    const headingText = this.heading.trim() || this._t("reviews.carouselHeading", "What Our Customers Say");
    const countLabel =
      this._data.totalReviews === 1
        ? this._t("reviews.singleReviewCount", "1 review")
        : this._t("reviews.pluralReviewCount", "{0} reviews", this._data.totalReviews);

    return html`
      <section dir=${this._dir} part="section">
        <div class="header">
          <h2 class="heading">${headingText}</h2>
          <div class="summary-pill">
            ${this._renderStars(this._data.averageRating, 17)}
            <span class="summary-score">${this._formatScore(this._data.averageRating)}</span>
            <span>(${countLabel})</span>
          </div>
        </div>

        <div class="grid" part="grid">
          ${this._data.reviews.map((item) => {
            const productUrl = resolveProductUrl(item.productUrl, this.storePrefix);
            const productImg = resolveSafeImageUrl(item.productImageUrl);
            return html`
              <article class="card" part="card">
                <div class="card-top">
                  ${this._renderStars(item.rating, 15)}
                  ${item.isVerifiedBuyer
                    ? html`<span class="verified">✓ ${this._t("reviews.verifiedBuyer", "Verified Buyer")}</span>`
                    : nothing}
                </div>
                ${item.title ? html`<h3 class="card-title">${item.title}</h3>` : nothing}
                <p class="card-body">${item.body}</p>
                <div class="card-author">
                  ${item.authorName}${item.reviewerLocation ? ` · ${item.reviewerLocation}` : ""}
                </div>
                ${item.productName
                  ? productUrl
                    ? html`
                        <a class="card-product" href=${productUrl}>
                          ${productImg ? html`<img src=${productImg} alt=${item.productName} loading="lazy" />` : nothing}
                          <span>${item.productName}</span>
                        </a>
                      `
                    : html`
                        <div class="card-product">
                          ${productImg ? html`<img src=${productImg} alt=${item.productName} loading="lazy" />` : nothing}
                          <span>${item.productName}</span>
                        </div>
                      `
                  : nothing}
              </article>
            `;
          })}
        </div>
      </section>
    `;
  }
}

defineCustomElement("merchello-reviews-carousel", MerchelloReviewsCarouselElement);

declare global {
  interface HTMLElementTagNameMap {
    "merchello-reviews-carousel": MerchelloReviewsCarouselElement;
  }
}
