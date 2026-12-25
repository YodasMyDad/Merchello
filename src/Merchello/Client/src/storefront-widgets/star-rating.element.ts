import { LitElement, html, css, nothing, svg } from "lit";
import { property, state } from "lit/decorators.js";
import type { ReviewSummaryDto } from "./review-types.js";
import {
  booleanAttrConverter,
  buildRequestInit,
  defineCustomElement,
  fetchWidgetLocalization,
  formatWidgetString,
  resolveStoreKey,
  resolveWidgetCulture,
  resolveWidgetDirection,
  shouldFetchWidgetLocalization,
} from "./widget-utils.js";

/**
 * Compact drop-in star rating badge widget.
 * Usage: `<merchello-star-rating product-root-id="..." hide-if-empty compact scroll-to="#reviews"></merchello-star-rating>`
 */
export class MerchelloStarRatingElement extends LitElement {
  @property({ type: String, attribute: "product-root-id" })
  productRootId = "";

  @property({ type: String, attribute: "api-base" })
  apiBase = "/api/merchello/storefront/reviews";

  @property({ attribute: "hide-if-empty", converter: booleanAttrConverter })
  hideIfEmpty = false;

  @property({ converter: booleanAttrConverter })
  compact = false;

  @property({ type: String, attribute: "scroll-to" })
  scrollToSelector = "";

  @property({ type: String, attribute: "store-key" })
  storeKey = "";

  @property({ type: String })
  culture = "";

  @property({ type: String })
  credentials: RequestCredentials = "same-origin";

  @state() private _summary: ReviewSummaryDto | null = null;
  @state() private _isLoading = false;
  @state() private _strings: Record<string, string> = {};
  @state() private _dir: "ltr" | "rtl" = "ltr";

  private _loadSeq = 0;

  static override readonly styles = css`
    :host {
      display: inline-flex;
      align-items: center;
      font-family: var(--merchello-font, system-ui, -apple-system, sans-serif);
      color: var(--merchello-ink, #111827);
      line-height: 1.25;
    }

    .badge {
      display: inline-flex;
      align-items: center;
      gap: 0.35rem;
      font-size: 0.875rem;
      background: none;
      border: none;
      padding: 0;
      color: inherit;
      font: inherit;
    }

    .badge--interactive {
      cursor: pointer;
    }

    .badge--interactive:hover .count {
      text-decoration: underline;
    }

    .badge:focus-visible {
      outline: 2px solid var(--merchello-accent, #111827);
      outline-offset: 2px;
      border-radius: 4px;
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

    .score {
      font-weight: 600;
      font-variant-numeric: tabular-nums;
    }

    .count {
      color: var(--merchello-muted, #6b7280);
      font-variant-numeric: tabular-nums;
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
    if (changed.has("productRootId") || changed.has("apiBase") || changed.has("storeKey")) {
      void this._loadSummary();
    }
  }

  private _t(key: string, fallback: string, ...args: Array<string | number>): string {
    return formatWidgetString(this._strings, key, fallback, ...args);
  }

  private async _loadLocalization(): Promise<void> {
    if (!shouldFetchWidgetLocalization(this.culture)) {
      return;
    }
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

  private async _loadSummary(): Promise<void> {
    const id = this.productRootId?.trim();
    if (!id) {
      this._summary = null;
      return;
    }

    const seq = ++this._loadSeq;
    this._isLoading = true;
    try {
      const base = this.apiBase.replace(/\/+$/, "");
      const res = await fetch(
        `${base}/products/${encodeURIComponent(id)}/summary`,
        buildRequestInit(resolveStoreKey(this.storeKey), this.credentials),
      );
      if (seq !== this._loadSeq) return;
      if (!res.ok) {
        this._summary = null;
        return;
      }
      this._summary = (await res.json()) as ReviewSummaryDto;
    } catch {
      if (seq === this._loadSeq) {
        this._summary = null;
      }
    } finally {
      if (seq === this._loadSeq) {
        this._isLoading = false;
      }
    }
  }

  private _handleClick(): void {
    const selector = this.scrollToSelector?.trim();
    if (!selector) return;
    try {
      const target = document.querySelector(selector);
      target?.scrollIntoView({ behavior: "smooth", block: "start" });
    } catch {
      // Ignore invalid CSS selectors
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

  private _renderStars(rating: number): unknown {
    const stars = [1, 2, 3, 4, 5];
    const size = this.compact ? 14 : 16;
    return html`
      <span class="stars" aria-hidden="true">
        ${stars.map((index) => {
          const filled = rating >= index - 0.25;
          return svg`<svg width="${size}" height="${size}" viewBox="0 0 20 20" class="${filled ? "star-filled" : "star-empty"}" fill="currentColor"><path d="M10 1.5l2.63 5.33 5.88.86-4.26 4.15 1 5.86L10 14.93l-5.25 2.77 1-5.86L1.49 7.69l5.88-.86L10 1.5z"/></svg>`;
        })}
      </span>
    `;
  }

  override render(): unknown {
    if (this._isLoading || !this._summary || !this._summary.enabled) {
      return nothing;
    }

    const total = this._summary.totalReviews;
    if (total <= 0 && this.hideIfEmpty) {
      return nothing;
    }

    const avg = this._summary.averageRating;
    const scoreText = total > 0 ? this._formatScore(avg) : "";
    const countLabel = total === 1
      ? this._t("reviews.singleReviewCount", "1 review")
      : this._t("reviews.pluralReviewCount", "{0} reviews", total);
    const ariaLabel = total > 0
      ? this._t("reviews.ratingAriaLabel", "{0} out of 5 stars based on {1}", scoreText, countLabel)
      : this._t("reviews.noReviewsYet", "No reviews yet");

    const inner = html`
      ${this._renderStars(avg)}
      ${total > 0 && !this.compact ? html`<span class="score">${scoreText}</span>` : nothing}
      <span class="count">(${this.compact ? total : countLabel})</span>
    `;

    if (this.scrollToSelector?.trim()) {
      return html`
        <button
          type="button"
          class="badge badge--interactive"
          dir=${this._dir}
          part="badge"
          aria-label=${ariaLabel}
          @click=${this._handleClick}>
          ${inner}
        </button>
      `;
    }

    return html`
      <span class="badge" dir=${this._dir} part="badge" aria-label=${ariaLabel}>
        ${inner}
      </span>
    `;
  }
}

defineCustomElement("merchello-star-rating", MerchelloStarRatingElement);

declare global {
  interface HTMLElementTagNameMap {
    "merchello-star-rating": MerchelloStarRatingElement;
  }
}
