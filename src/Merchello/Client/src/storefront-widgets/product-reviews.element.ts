import { LitElement, html, css, nothing, svg } from "lit";
import { property, state } from "lit/decorators.js";
import type {
  ProductReviewDto,
  ProductReviewPageDto,
  ReviewPhotoDto,
  ReviewPhotoUploadResultDto,
  ReviewSortOrderValue,
  ReviewSummaryDto,
  ReviewVoteResultDto,
} from "./review-types.js";
import {
  buildRequestInit,
  defineCustomElement,
  fetchWidgetLocalization,
  formatWidgetString,
  resolveSafeImageUrl,
  resolveStoreKey,
  resolveWidgetCulture,
  resolveWidgetDirection,
  shouldFetchWidgetLocalization,
} from "./widget-utils.js";

const REVIEW_SORT_BY_NAME: Record<string, ReviewSortOrderValue> = {
  mostrecent: "MostRecent",
  highestrated: "HighestRated",
  lowestrated: "LowestRated",
  mosthelpful: "MostHelpful",
};

const REVIEW_SORT_BY_NUMBER: Record<number, ReviewSortOrderValue> = {
  0: "MostRecent",
  1: "HighestRated",
  2: "LowestRated",
  3: "MostHelpful",
};

/**
 * Parses the optional HTML `sort` attribute (case-insensitive ReviewSortOrder enum names only).
 * Unrecognised values return null so the store's Default Review Sort Order applies.
 */
export function parseReviewSortAttribute(value: string | null | undefined): ReviewSortOrderValue | null {
  if (typeof value !== "string") return null;
  const normalized = value.trim().toLowerCase();
  return normalized ? (REVIEW_SORT_BY_NAME[normalized] ?? null) : null;
}

/**
 * Normalises a `sortBy` value returned by the storefront API (handles both string enum names
 * and numeric ReviewSortOrder values 0..3).
 */
export function normalizeReviewSortResponse(value: unknown): ReviewSortOrderValue | null {
  if (typeof value === "number" && Number.isInteger(value)) {
    return REVIEW_SORT_BY_NUMBER[value] ?? null;
  }
  if (typeof value === "string") {
    const trimmed = value.trim();
    if (!trimmed) return null;
    const byName = REVIEW_SORT_BY_NAME[trimmed.toLowerCase()];
    if (byName) return byName;
    if (/^\d+$/.test(trimmed)) {
      return REVIEW_SORT_BY_NUMBER[Number(trimmed)] ?? null;
    }
  }
  return null;
}

/**
 * Full Judge.me-caliber drop-in Product Reviews widget:
 * - Overall rating + interactive 5★–1★ distribution histogram bars
 * - Customer photo gallery strip + keyboard-accessible lightbox modal
 * - Filter chips (All, 5★..1★, With Photos, Verified Buyers) & sort dropdown
 * - Verified buyer badges, variant tags, merchant reply callout boxes, helpful (Yes/No) voting, pagination
 * - Collapsible Write a Review form with star picker, multi-photo uploader & honeypot spam guard
 */
export class MerchelloProductReviewsElement extends LitElement {
  @property({ type: String, attribute: "product-root-id" })
  productRootId = "";

  @property({ type: String, attribute: "product-id" })
  productId = "";

  @property({ type: String, attribute: "api-base" })
  apiBase = "/api/merchello/storefront/reviews";

  @property({ type: Number, attribute: "page-size" })
  pageSize = 10;

  @property({ type: String })
  sort = "";

  @property({ type: String, attribute: "store-key" })
  storeKey = "";

  @property({ type: String })
  culture = "";

  @property({ type: String })
  credentials: RequestCredentials = "include";

  @state() private _summary: ReviewSummaryDto | null = null;
  @state() private _page: ProductReviewPageDto | null = null;
  @state() private _isLoading = false;
  @state() private _errorMessage: string | null = null;
  @state() private _strings: Record<string, string> = {};
  @state() private _dir: "ltr" | "rtl" = "ltr";

  // Filters & sorting
  @state() private _selectedRating: number | null = null;
  @state() private _verifiedOnly = false;
  @state() private _withPhotosOnly = false;
  @state() private _explicitSortBy: ReviewSortOrderValue | null = null;
  @state() private _appliedSortBy: ReviewSortOrderValue = "MostRecent";
  @state() private _currentPage = 1;

  // Lightbox
  @state() private _lightboxPhotos: ReviewPhotoDto[] = [];
  @state() private _lightboxIndex = -1;

  // Write review form
  @state() private _showForm = false;
  @state() private _formRating = 5;
  @state() private _formName = "";
  @state() private _formEmail = "";
  @state() private _formLocation = "";
  @state() private _formTitle = "";
  @state() private _formBody = "";
  @state() private _formWebsite = "";
  @state() private _uploadedPhotos: ReviewPhotoUploadResultDto[] = [];
  @state() private _isUploadingPhoto = false;
  @state() private _isSubmitting = false;
  @state() private _formError: string | null = null;
  @state() private _formSuccess: string | null = null;
  @state() private _votedReviews: Record<string, boolean> = {};

  private _loadSeq = 0;

  static override readonly styles = css`
    :host {
      display: block;
      font-family: var(--merchello-font, system-ui, -apple-system, sans-serif);
      color: var(--merchello-ink, #111827);
      line-height: 1.5;
    }

    .container {
      background: var(--merchello-bg, #ffffff);
      border: 1px solid var(--merchello-border, #e5e7eb);
      border-radius: var(--merchello-radius, 12px);
      padding: 1.5rem;
    }

    .header-grid {
      display: grid;
      grid-template-columns: minmax(180px, 1fr) minmax(240px, 2fr) auto;
      gap: 1.5rem;
      align-items: center;
      padding-bottom: 1.25rem;
      border-bottom: 1px solid var(--merchello-border, #e5e7eb);
    }

    @media (max-width: 768px) {
      .header-grid {
        grid-template-columns: 1fr;
        gap: 1rem;
      }
    }

    .overview {
      display: flex;
      flex-direction: column;
      gap: 0.35rem;
    }

    .overview-score {
      font-size: 2.25rem;
      font-weight: 700;
      line-height: 1.1;
      font-variant-numeric: tabular-nums;
    }

    .overview-count {
      font-size: 0.875rem;
      color: var(--merchello-muted, #6b7280);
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

    .histogram {
      display: flex;
      flex-direction: column;
      gap: 0.35rem;
    }

    .hist-row {
      display: grid;
      grid-template-columns: 3.2rem 1fr 2.5rem;
      align-items: center;
      gap: 0.5rem;
      background: none;
      border: none;
      padding: 0.15rem 0.25rem;
      border-radius: 4px;
      cursor: pointer;
      color: inherit;
      font: inherit;
      font-size: 0.82rem;
      text-align: start;
    }

    .hist-row:hover,
    .hist-row.active {
      background: var(--merchello-surface-subtle, #f3f4f6);
    }

    .hist-track {
      display: block;
      height: 8px;
      background: var(--merchello-surface-subtle, #f3f4f6);
      border-radius: 9999px;
      overflow: hidden;
    }

    .hist-fill {
      display: block;
      height: 100%;
      background: var(--merchello-star-color, #f59e0b);
      border-radius: 9999px;
    }

    .hist-count {
      text-align: end;
      color: var(--merchello-muted, #6b7280);
      font-variant-numeric: tabular-nums;
    }

    .btn-primary {
      display: inline-flex;
      align-items: center;
      justify-content: center;
      gap: 0.4rem;
      background: var(--merchello-accent, #111827);
      color: var(--merchello-accent-contrast, #ffffff);
      border: 1px solid transparent;
      border-radius: var(--merchello-radius, 8px);
      padding: 0.6rem 1.15rem;
      font-size: 0.9rem;
      font-weight: 600;
      cursor: pointer;
    }

    .btn-primary:disabled {
      opacity: 0.55;
      cursor: not-allowed;
    }

    .btn-secondary {
      display: inline-flex;
      align-items: center;
      justify-content: center;
      gap: 0.35rem;
      background: var(--merchello-bg, #ffffff);
      color: var(--merchello-ink, #111827);
      border: 1px solid var(--merchello-border, #e5e7eb);
      border-radius: var(--merchello-radius, 8px);
      padding: 0.4rem 0.75rem;
      font-size: 0.85rem;
      cursor: pointer;
    }

    .gallery-strip {
      display: flex;
      gap: 0.5rem;
      overflow-x: auto;
      padding: 1rem 0;
      border-bottom: 1px solid var(--merchello-border, #e5e7eb);
    }

    .gallery-thumb {
      width: 68px;
      height: 68px;
      flex: 0 0 auto;
      padding: 0;
      border: 1px solid var(--merchello-border, #e5e7eb);
      border-radius: 8px;
      overflow: hidden;
      background: var(--merchello-surface-subtle, #f3f4f6);
      cursor: pointer;
    }

    .gallery-thumb img {
      width: 100%;
      height: 100%;
      object-fit: cover;
      display: block;
    }

    .toolbar {
      display: flex;
      flex-wrap: wrap;
      align-items: center;
      justify-content: space-between;
      gap: 0.75rem;
      padding: 1rem 0;
      border-bottom: 1px solid var(--merchello-border, #e5e7eb);
    }

    .chips {
      display: flex;
      flex-wrap: wrap;
      gap: 0.4rem;
    }

    .chip {
      border: 1px solid var(--merchello-border, #e5e7eb);
      background: var(--merchello-bg, #ffffff);
      color: var(--merchello-ink, #111827);
      border-radius: var(--merchello-radius-pill, 9999px);
      padding: 0.3rem 0.75rem;
      font-size: 0.82rem;
      cursor: pointer;
    }

    .chip.active {
      background: var(--merchello-accent, #111827);
      color: var(--merchello-accent-contrast, #ffffff);
      border-color: var(--merchello-accent, #111827);
    }

    .sort-select {
      border: 1px solid var(--merchello-border, #e5e7eb);
      border-radius: 8px;
      padding: 0.38rem 0.65rem;
      font: inherit;
      font-size: 0.85rem;
      background: var(--merchello-bg, #ffffff);
      color: inherit;
    }

    .write-form {
      margin: 1rem 0;
      padding: 1.25rem;
      background: var(--merchello-surface-subtle, #f9fafb);
      border: 1px solid var(--merchello-border, #e5e7eb);
      border-radius: var(--merchello-radius, 10px);
    }

    .form-grid {
      display: grid;
      grid-template-columns: repeat(auto-fit, minmax(200px, 1fr));
      gap: 0.75rem;
      margin-bottom: 0.75rem;
    }

    .field {
      display: flex;
      flex-direction: column;
      gap: 0.25rem;
      margin-bottom: 0.75rem;
    }

    .field label {
      font-size: 0.82rem;
      font-weight: 600;
    }

    .field input,
    .field textarea {
      border: 1px solid var(--merchello-border, #d1d5db);
      border-radius: 8px;
      padding: 0.55rem 0.75rem;
      font: inherit;
      font-size: 0.9rem;
      background: var(--merchello-bg, #ffffff);
      color: inherit;
    }

    .field textarea {
      min-height: 96px;
      resize: vertical;
    }

    .star-picker {
      display: inline-flex;
      gap: 4px;
    }

    .star-pick-btn {
      background: none;
      border: none;
      padding: 2px;
      cursor: pointer;
      color: var(--merchello-star-empty, #d1d5db);
    }

    .star-pick-btn.active {
      color: var(--merchello-star-color, #f59e0b);
    }

    .honeypot {
      position: absolute;
      inset-inline-start: -9999px;
      opacity: 0;
      pointer-events: none;
    }

    .upload-thumbs {
      display: flex;
      flex-wrap: wrap;
      gap: 0.5rem;
      margin-top: 0.5rem;
    }

    .upload-thumb {
      position: relative;
      width: 60px;
      height: 60px;
    }

    .upload-thumb img {
      width: 100%;
      height: 100%;
      object-fit: cover;
      border-radius: 6px;
    }

    .upload-thumb button {
      position: absolute;
      top: -6px;
      inset-inline-end: -6px;
      width: 20px;
      height: 20px;
      border-radius: 9999px;
      border: none;
      background: #111827;
      color: #ffffff;
      cursor: pointer;
      font-size: 12px;
      line-height: 1;
    }

    .review-list {
      display: flex;
      flex-direction: column;
    }

    .review-item {
      padding: 1.25rem 0;
      border-bottom: 1px solid var(--merchello-border, #e5e7eb);
    }

    .review-item:last-child {
      border-bottom: none;
    }

    .review-top {
      display: flex;
      flex-wrap: wrap;
      align-items: center;
      justify-content: space-between;
      gap: 0.5rem;
      margin-bottom: 0.45rem;
    }

    .review-meta {
      display: flex;
      flex-wrap: wrap;
      align-items: center;
      gap: 0.5rem;
      font-size: 0.85rem;
    }

    .author-name {
      font-weight: 600;
    }

    .verified-badge {
      display: inline-flex;
      align-items: center;
      gap: 0.25rem;
      font-size: 0.75rem;
      font-weight: 600;
      color: var(--merchello-success, #0f6d43);
      background: color-mix(in srgb, var(--merchello-success, #0f6d43) 12%, transparent);
      padding: 0.12rem 0.55rem;
      border-radius: 9999px;
    }

    .variant-tag,
    .location-tag,
    .review-date {
      font-size: 0.8rem;
      color: var(--merchello-muted, #6b7280);
    }

    .review-title {
      margin: 0.35rem 0 0.25rem;
      font-size: 1rem;
      font-weight: 600;
    }

    .review-body {
      margin: 0;
      white-space: pre-line;
      font-size: 0.94rem;
    }

    .review-photos {
      display: flex;
      flex-wrap: wrap;
      gap: 0.5rem;
      margin-top: 0.75rem;
    }

    .merchant-reply {
      margin-top: 0.85rem;
      padding: 0.75rem 1rem;
      background: var(--merchello-surface-subtle, #f3f4f6);
      border-inline-start: 3px solid var(--merchello-accent, #111827);
      border-radius: 6px;
      font-size: 0.88rem;
    }

    .merchant-reply-header {
      font-weight: 600;
      margin-bottom: 0.25rem;
      font-size: 0.82rem;
    }

    .review-footer {
      display: flex;
      align-items: center;
      gap: 0.5rem;
      margin-top: 0.75rem;
      font-size: 0.8rem;
      color: var(--merchello-muted, #6b7280);
    }

    .vote-btn {
      background: none;
      border: 1px solid var(--merchello-border, #e5e7eb);
      border-radius: 6px;
      padding: 0.2rem 0.55rem;
      font: inherit;
      font-size: 0.78rem;
      cursor: pointer;
      color: inherit;
    }

    .vote-btn.voted {
      border-color: var(--merchello-accent, #111827);
      color: var(--merchello-ink, #111827);
      font-weight: 600;
    }

    .pagination {
      display: flex;
      align-items: center;
      justify-content: center;
      gap: 0.75rem;
      margin-top: 1.25rem;
      font-size: 0.875rem;
    }

    .notice {
      padding: 0.75rem 1rem;
      border-radius: 8px;
      font-size: 0.875rem;
      margin: 0.75rem 0;
    }

    .notice--error {
      background: color-mix(in srgb, var(--merchello-danger, #b91c1c) 10%, transparent);
      color: var(--merchello-danger, #b91c1c);
    }

    .notice--success {
      background: color-mix(in srgb, var(--merchello-success, #0f6d43) 12%, transparent);
      color: var(--merchello-success, #0f6d43);
    }

    .empty {
      padding: 2rem 1rem;
      text-align: center;
      color: var(--merchello-muted, #6b7280);
    }

    .lightbox-backdrop {
      position: fixed;
      inset: 0;
      background: rgba(0, 0, 0, 0.82);
      display: flex;
      align-items: center;
      justify-content: center;
      z-index: 9999;
      padding: 1.5rem;
    }

    .lightbox-dialog {
      position: relative;
      max-width: 90vw;
      max-height: 90vh;
      display: flex;
      align-items: center;
      gap: 0.75rem;
    }

    .lightbox-dialog img {
      max-width: 80vw;
      max-height: 82vh;
      border-radius: 8px;
      object-fit: contain;
    }

    .lightbox-btn {
      background: rgba(255, 255, 255, 0.16);
      color: #ffffff;
      border: 1px solid rgba(255, 255, 255, 0.3);
      border-radius: 9999px;
      width: 40px;
      height: 40px;
      font-size: 20px;
      cursor: pointer;
    }

    .lightbox-close {
      position: fixed;
      top: 16px;
      inset-inline-end: 16px;
    }
  `;

  override connectedCallback(): void {
    super.connectedCallback();
    this._dir = resolveWidgetDirection(this.culture);
    window.addEventListener("keydown", this._handleKeyDown);
    void this._loadLocalization();
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    window.removeEventListener("keydown", this._handleKeyDown);
  }

  override willUpdate(changed: Map<PropertyKey, unknown>): void {
    if (changed.has("culture") && changed.get("culture") !== undefined) {
      this._dir = resolveWidgetDirection(this.culture);
      void this._loadLocalization();
    }
    const reloadKeyChanged =
      changed.has("productRootId") || changed.has("apiBase") || changed.has("storeKey");
    if (reloadKeyChanged || changed.has("sort")) {
      this._syncSortFromAttribute(reloadKeyChanged);
      this._currentPage = 1;
    }
    if (reloadKeyChanged) {
      void this._loadAll();
    } else if (changed.has("sort")) {
      void this._loadPageOnly();
    }
  }

  private _syncSortFromAttribute(resetAppliedWhenUnset = false): void {
    const parsed = parseReviewSortAttribute(this.sort);
    this._explicitSortBy = parsed;
    if (parsed) {
      this._appliedSortBy = parsed;
    } else if (resetAppliedWhenUnset) {
      this._appliedSortBy = "MostRecent";
    }
  }

  private _applyPageResponse(page: ProductReviewPageDto): void {
    this._page = page;
    const resolvedSort = normalizeReviewSortResponse(page.sortBy);
    if (resolvedSort) {
      this._appliedSortBy = resolvedSort;
    }
  }

  private readonly _handleKeyDown = (e: KeyboardEvent): void => {
    if (this._lightboxIndex < 0) return;
    if (e.key === "Escape") {
      this._closeLightbox();
    } else if (e.key === "ArrowLeft") {
      this._stepLightbox(-1);
    } else if (e.key === "ArrowRight") {
      this._stepLightbox(1);
    }
  };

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

  private async _loadAll(): Promise<void> {
    const id = this.productRootId?.trim();
    if (!id) return;

    const seq = ++this._loadSeq;
    this._isLoading = true;
    this._errorMessage = null;

    try {
      const base = this.apiBase.replace(/\/+$/, "");
      const init = buildRequestInit(resolveStoreKey(this.storeKey), this.credentials);

      const [sumRes, listRes] = await Promise.all([
        fetch(`${base}/products/${encodeURIComponent(id)}/summary`, init),
        fetch(this._buildListUrl(base, id), init),
      ]);

      if (seq !== this._loadSeq) return;

      if (sumRes.ok) {
        this._summary = (await sumRes.json()) as ReviewSummaryDto;
      }
      if (listRes.ok) {
        this._applyPageResponse((await listRes.json()) as ProductReviewPageDto);
      }
    } catch {
      if (seq === this._loadSeq) {
        this._errorMessage = this._t("reviews.loadError", "Unable to load customer reviews right now.");
      }
    } finally {
      if (seq === this._loadSeq) {
        this._isLoading = false;
      }
    }
  }

  private async _loadPageOnly(): Promise<void> {
    const id = this.productRootId?.trim();
    if (!id) return;

    const seq = ++this._loadSeq;
    this._isLoading = true;
    try {
      const base = this.apiBase.replace(/\/+$/, "");
      const res = await fetch(
        this._buildListUrl(base, id),
        buildRequestInit(resolveStoreKey(this.storeKey), this.credentials),
      );
      if (seq !== this._loadSeq) return;
      if (res.ok) {
        this._applyPageResponse((await res.json()) as ProductReviewPageDto);
      }
    } catch {
      if (seq === this._loadSeq) {
        this._errorMessage = this._t("reviews.loadError", "Unable to load customer reviews right now.");
      }
    } finally {
      if (seq === this._loadSeq) {
        this._isLoading = false;
      }
    }
  }

  private _buildListUrl(base: string, productRootId: string): string {
    const params = new URLSearchParams();
    params.set("page", String(this._currentPage));
    params.set("pageSize", String(Math.max(1, Math.min(50, this.pageSize || 10))));
    if (this._explicitSortBy) {
      params.set("sortBy", this._explicitSortBy);
    }
    if (this._selectedRating !== null) {
      params.set("rating", String(this._selectedRating));
    }
    if (this._verifiedOnly) {
      params.set("verifiedOnly", "true");
    }
    if (this._withPhotosOnly) {
      params.set("withPhotosOnly", "true");
    }
    return `${base}/products/${encodeURIComponent(productRootId)}?${params.toString()}`;
  }

  private _selectRatingFilter(star: number | null): void {
    this._selectedRating = this._selectedRating === star ? null : star;
    this._currentPage = 1;
    void this._loadPageOnly();
  }

  private _toggleVerified(): void {
    this._verifiedOnly = !this._verifiedOnly;
    this._currentPage = 1;
    void this._loadPageOnly();
  }

  private _togglePhotos(): void {
    this._withPhotosOnly = !this._withPhotosOnly;
    this._currentPage = 1;
    void this._loadPageOnly();
  }

  private _changeSort(e: Event): void {
    const selected = parseReviewSortAttribute((e.target as HTMLSelectElement).value);
    if (!selected) return;
    this._explicitSortBy = selected;
    this._appliedSortBy = selected;
    this._currentPage = 1;
    void this._loadPageOnly();
  }

  private _goToPage(page: number): void {
    this._currentPage = page;
    void this._loadPageOnly();
  }

  private _openLightbox(photos: ReviewPhotoDto[], index: number): void {
    this._lightboxPhotos = photos;
    this._lightboxIndex = index;
  }

  private _closeLightbox(): void {
    this._lightboxIndex = -1;
  }

  private _stepLightbox(delta: number): void {
    if (this._lightboxPhotos.length === 0) return;
    this._lightboxIndex =
      (this._lightboxIndex + delta + this._lightboxPhotos.length) % this._lightboxPhotos.length;
  }

  private async _handlePhotoInput(e: Event): Promise<void> {
    const input = e.target as HTMLInputElement;
    const files = Array.from(input.files ?? []);
    if (files.length === 0 || !this._summary) return;

    const maxPhotos = this._summary.maxPhotosPerReview || 4;
    this._isUploadingPhoto = true;
    this._formError = null;

    try {
      const base = this.apiBase.replace(/\/+$/, "");
      for (const file of files) {
        if (this._uploadedPhotos.length >= maxPhotos) break;
        const fd = new FormData();
        fd.append("file", file);
        const res = await fetch(
          `${base}/photos`,
          buildRequestInit(resolveStoreKey(this.storeKey), this.credentials, {
            method: "POST",
            body: fd,
          }),
        );
        const data = (await res.json()) as ReviewPhotoUploadResultDto & { message?: string };
        if (!res.ok) {
          throw new Error(data.message || this._t("reviews.photoUploadFailed", "Photo upload failed."));
        }
        this._uploadedPhotos = [...this._uploadedPhotos, data];
      }
    } catch (err) {
      this._formError =
        err instanceof Error ? err.message : this._t("reviews.photoUploadFailed", "Photo upload failed.");
    } finally {
      this._isUploadingPhoto = false;
      input.value = "";
    }
  }

  private _removeUploadedPhoto(token: string): void {
    this._uploadedPhotos = this._uploadedPhotos.filter((p) => p.token !== token);
  }

  private async _handleSubmit(e: Event): Promise<void> {
    e.preventDefault();
    if (this._isSubmitting || !this.productRootId) return;

    this._isSubmitting = true;
    this._formError = null;
    this._formSuccess = null;

    try {
      const base = this.apiBase.replace(/\/+$/, "");
      const res = await fetch(
        base,
        buildRequestInit(resolveStoreKey(this.storeKey), this.credentials, {
          method: "POST",
          headers: { "Content-Type": "application/json" },
          body: JSON.stringify({
            productRootId: this.productRootId,
            productId: this.productId || null,
            authorName: this._formName.trim(),
            authorEmail: this._formEmail.trim() || null,
            reviewerLocation: this._formLocation.trim() || null,
            rating: this._formRating,
            title: this._formTitle.trim() || null,
            body: this._formBody.trim(),
            photoTokens: this._uploadedPhotos.map((p) => p.token),
            website: this._formWebsite,
          }),
        }),
      );

      const data = (await res.json()) as { message?: string };
      if (!res.ok) {
        throw new Error(data.message || this._t("reviews.submitError", "Unable to submit your review."));
      }

      this._formSuccess = this._t(
        "reviews.submitSuccess",
        "Thank you! Your review has been submitted.",
      );
      this._formName = "";
      this._formEmail = "";
      this._formLocation = "";
      this._formTitle = "";
      this._formBody = "";
      this._formRating = 5;
      this._uploadedPhotos = [];
      this._showForm = false;
      this._currentPage = 1;
      await this._loadAll();
    } catch (err) {
      this._formError =
        err instanceof Error ? err.message : this._t("reviews.submitError", "Unable to submit your review.");
    } finally {
      this._isSubmitting = false;
    }
  }

  private async _handleVote(review: ProductReviewDto, isHelpful: boolean): Promise<void> {
    try {
      const base = this.apiBase.replace(/\/+$/, "");
      const res = await fetch(
        `${base}/${encodeURIComponent(review.id)}/vote`,
        buildRequestInit(resolveStoreKey(this.storeKey), this.credentials, {
          method: "POST",
          headers: { "Content-Type": "application/json" },
          body: JSON.stringify({ isHelpful }),
        }),
      );
      if (!res.ok) return;
      const updated = (await res.json()) as ReviewVoteResultDto;
      this._votedReviews = { ...this._votedReviews, [review.id]: updated.userVoteIsHelpful };
      if (this._page) {
        this._page = {
          ...this._page,
          items: this._page.items.map((item) =>
            item.id === review.id
              ? {
                  ...item,
                  helpfulYesCount: updated.helpfulYesCount,
                  helpfulNoCount: updated.helpfulNoCount,
                }
              : item,
          ),
        };
      }
    } catch {
      // Non-fatal vote error
    }
  }

  private _formatDate(iso: string): string {
    const locale = resolveWidgetCulture(this.culture) || undefined;
    try {
      return new Intl.DateTimeFormat(locale, {
        year: "numeric",
        month: "short",
        day: "numeric",
      }).format(new Date(iso));
    } catch {
      return iso.slice(0, 10);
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

  private _renderStars(rating: number, size = 16): unknown {
    return html`
      <span class="stars" aria-hidden="true">
        ${[1, 2, 3, 4, 5].map((n) => {
          const filled = rating >= n - 0.25;
          return svg`<svg width="${size}" height="${size}" viewBox="0 0 20 20" class="${filled ? "star-filled" : "star-empty"}" fill="currentColor"><path d="M10 1.5l2.63 5.33 5.88.86-4.26 4.15 1 5.86L10 14.93l-5.25 2.77 1-5.86L1.49 7.69l5.88-.86L10 1.5z"/></svg>`;
        })}
      </span>
    `;
  }

  private _collectGalleryPhotos(): ReviewPhotoDto[] {
    if (!this._page) return [];
    const all: ReviewPhotoDto[] = [];
    for (const review of this._page.items) {
      for (const photo of review.photos ?? []) {
        const safe = resolveSafeImageUrl(photo.url);
        if (safe) {
          all.push({ ...photo, url: safe });
        }
      }
    }
    return all;
  }

  override render(): unknown {
    if (this._summary && !this._summary.enabled) {
      return nothing;
    }

    const summary = this._summary;
    const total = summary?.totalReviews ?? 0;
    const galleryPhotos = this._collectGalleryPhotos();

    return html`
      <section class="container" dir=${this._dir} part="container" aria-label=${this._t("reviews.heading", "Customer Reviews")}>
        <div class="header-grid">
          <div class="overview">
            <div class="overview-score">${total > 0 && summary ? this._formatScore(summary.averageRating) : "—"}</div>
            ${this._renderStars(summary?.averageRating ?? 0, 20)}
            <div class="overview-count">
              ${total === 1
                ? this._t("reviews.basedOnSingle", "Based on 1 review")
                : this._t("reviews.basedOnPlural", "Based on {0} reviews", total)}
            </div>
          </div>

          <div class="histogram">
            ${[5, 4, 3, 2, 1].map((star) => {
              const count = summary?.ratingCounts?.[String(star)] ?? 0;
              const pct = total > 0 ? Math.round((count / total) * 100) : 0;
              return html`
                <button
                  type="button"
                  class="hist-row ${this._selectedRating === star ? "active" : ""}"
                  @click=${() => this._selectRatingFilter(star)}
                  aria-pressed=${this._selectedRating === star ? "true" : "false"}>
                  <span>${star} ★</span>
                  <span class="hist-track"><span class="hist-fill" style="width:${pct}%"></span></span>
                  <span class="hist-count">${count}</span>
                </button>
              `;
            })}
          </div>

          <div>
            ${summary?.allowsSubmissions
              ? html`
                  <button
                    type="button"
                    class="btn-primary"
                    @click=${() => {
                      this._showForm = !this._showForm;
                      this._formError = null;
                    }}>
                    ${this._showForm
                      ? this._t("reviews.cancelReview", "Cancel")
                      : this._t("reviews.writeReview", "Write a Review")}
                  </button>
                `
              : nothing}
          </div>
        </div>

        ${this._formSuccess
          ? html`<div class="notice notice--success" role="status">${this._formSuccess}</div>`
          : nothing}
        ${this._errorMessage
          ? html`<div class="notice notice--error" role="alert">${this._errorMessage}</div>`
          : nothing}

        ${this._showForm && summary?.allowsSubmissions ? this._renderWriteForm(summary) : nothing}

        ${galleryPhotos.length > 0
          ? html`
              <div class="gallery-strip" aria-label=${this._t("reviews.customerPhotos", "Customer Photos")}>
                ${galleryPhotos.map(
                  (photo, idx) => html`
                    <button
                      type="button"
                      class="gallery-thumb"
                      @click=${() => this._openLightbox(galleryPhotos, idx)}
                      aria-label=${photo.altText || this._t("reviews.viewPhoto", "View review photo")}>
                      <img src=${photo.url} alt=${photo.altText || ""} loading="lazy" />
                    </button>
                  `,
                )}
              </div>
            `
          : nothing}

        <div class="toolbar">
          <div class="chips" role="group" aria-label=${this._t("reviews.filterReviews", "Filter reviews")}>
            <button
              type="button"
              class="chip ${this._selectedRating === null && !this._verifiedOnly && !this._withPhotosOnly ? "active" : ""}"
              @click=${() => {
                this._selectedRating = null;
                this._verifiedOnly = false;
                this._withPhotosOnly = false;
                this._currentPage = 1;
                void this._loadPageOnly();
              }}>
              ${this._t("reviews.filterAll", "All")}
            </button>
            <button
              type="button"
              class="chip ${this._withPhotosOnly ? "active" : ""}"
              @click=${this._togglePhotos}>
              ${this._t("reviews.filterWithPhotos", "With Photos")}
            </button>
            <button
              type="button"
              class="chip ${this._verifiedOnly ? "active" : ""}"
              @click=${this._toggleVerified}>
              ${this._t("reviews.filterVerified", "Verified Buyers")}
            </button>
            ${this._selectedRating !== null
              ? html`
                  <button
                    type="button"
                    class="chip active"
                    @click=${() => this._selectRatingFilter(null)}>
                    ${this._selectedRating} ★ ×
                  </button>
                `
              : nothing}
          </div>

          <select
            class="sort-select"
            aria-label=${this._t("reviews.sortBy", "Sort reviews")}
            .value=${this._appliedSortBy}
            @change=${this._changeSort}>
            <option value="MostRecent" ?selected=${this._appliedSortBy === "MostRecent"}>
              ${this._t("reviews.sortMostRecent", "Most Recent")}
            </option>
            <option value="HighestRated" ?selected=${this._appliedSortBy === "HighestRated"}>
              ${this._t("reviews.sortHighestRated", "Highest Rated")}
            </option>
            <option value="LowestRated" ?selected=${this._appliedSortBy === "LowestRated"}>
              ${this._t("reviews.sortLowestRated", "Lowest Rated")}
            </option>
            <option value="MostHelpful" ?selected=${this._appliedSortBy === "MostHelpful"}>
              ${this._t("reviews.sortMostHelpful", "Most Helpful")}
            </option>
          </select>
        </div>

        ${this._isLoading && !this._page
          ? html`<div class="empty">${this._t("reviews.loading", "Loading reviews...")}</div>`
          : this._page && this._page.items.length > 0
            ? html`
                <div class="review-list">
                  ${this._page.items.map((review) => this._renderReviewCard(review))}
                </div>
                ${this._page.totalPages > 1
                  ? html`
                      <div class="pagination">
                        <button
                          type="button"
                          class="btn-secondary"
                          ?disabled=${!this._page.hasPreviousPage}
                          @click=${() => this._goToPage(this._currentPage - 1)}>
                          ${this._t("reviews.previous", "Previous")}
                        </button>
                        <span>
                          ${this._t(
                            "reviews.pageOf",
                            "Page {0} of {1}",
                            this._page.pageIndex,
                            this._page.totalPages,
                          )}
                        </span>
                        <button
                          type="button"
                          class="btn-secondary"
                          ?disabled=${!this._page.hasNextPage}
                          @click=${() => this._goToPage(this._currentPage + 1)}>
                          ${this._t("reviews.next", "Next")}
                        </button>
                      </div>
                    `
                  : nothing}
              `
            : html`
                <div class="empty">
                  ${total === 0
                    ? this._t("reviews.beFirst", "Be the first to review this product.")
                    : this._t("reviews.noMatchingReviews", "No reviews match your selected filters.")}
                </div>
              `}
      </section>

      ${this._lightboxIndex >= 0 && this._lightboxPhotos[this._lightboxIndex]
        ? html`
            <div class="lightbox-backdrop" role="dialog" aria-modal="true" @click=${this._closeLightbox}>
              <button
                type="button"
                class="lightbox-btn lightbox-close"
                aria-label=${this._t("reviews.close", "Close")}
                @click=${this._closeLightbox}>
                ×
              </button>
              <div class="lightbox-dialog" @click=${(e: Event) => e.stopPropagation()}>
                ${this._lightboxPhotos.length > 1
                  ? html`
                      <button
                        type="button"
                        class="lightbox-btn"
                        aria-label=${this._t("reviews.previous", "Previous")}
                        @click=${() => this._stepLightbox(-1)}>
                        ‹
                      </button>
                    `
                  : nothing}
                <img
                  src=${this._lightboxPhotos[this._lightboxIndex].url}
                  alt=${this._lightboxPhotos[this._lightboxIndex].altText || ""} />
                ${this._lightboxPhotos.length > 1
                  ? html`
                      <button
                        type="button"
                        class="lightbox-btn"
                        aria-label=${this._t("reviews.next", "Next")}
                        @click=${() => this._stepLightbox(1)}>
                        ›
                      </button>
                    `
                  : nothing}
              </div>
            </div>
          `
        : nothing}
    `;
  }

  private _renderWriteForm(summary: ReviewSummaryDto): unknown {
    return html`
      <form class="write-form" @submit=${this._handleSubmit}>
        <div class="field">
          <label>${this._t("reviews.ratingLabel", "Rating")}</label>
          <div class="star-picker" role="radiogroup" aria-label=${this._t("reviews.ratingLabel", "Rating")}>
            ${[1, 2, 3, 4, 5].map(
              (star) => html`
                <button
                  type="button"
                  class="star-pick-btn ${star <= this._formRating ? "active" : ""}"
                  aria-label=${this._t("reviews.starOption", "{0} stars", star)}
                  aria-checked=${this._formRating === star ? "true" : "false"}
                  @click=${() => {
                    this._formRating = star;
                  }}>
                  ${svg`<svg width="26" height="26" viewBox="0 0 20 20" fill="currentColor"><path d="M10 1.5l2.63 5.33 5.88.86-4.26 4.15 1 5.86L10 14.93l-5.25 2.77 1-5.86L1.49 7.69l5.88-.86L10 1.5z"/></svg>`}
                </button>
              `,
            )}
          </div>
        </div>

        <div class="form-grid">
          <div class="field">
            <label for="mr-name">${this._t("reviews.nameLabel", "Your Name")}</label>
            <input
              id="mr-name"
              type="text"
              required
              maxlength="200"
              .value=${this._formName}
              @input=${(e: Event) => {
                this._formName = (e.target as HTMLInputElement).value;
              }} />
          </div>
          <div class="field">
            <label for="mr-email">${this._t("reviews.emailLabel", "Email (not published)")}</label>
            <input
              id="mr-email"
              type="email"
              maxlength="320"
              .value=${this._formEmail}
              @input=${(e: Event) => {
                this._formEmail = (e.target as HTMLInputElement).value;
              }} />
          </div>
          <div class="field">
            <label for="mr-location">${this._t("reviews.locationLabel", "Location (optional)")}</label>
            <input
              id="mr-location"
              type="text"
              maxlength="150"
              .value=${this._formLocation}
              @input=${(e: Event) => {
                this._formLocation = (e.target as HTMLInputElement).value;
              }} />
          </div>
        </div>

        <div class="field">
          <label for="mr-title">${this._t("reviews.titleLabel", "Review Headline (optional)")}</label>
          <input
            id="mr-title"
            type="text"
            maxlength="200"
            .value=${this._formTitle}
            @input=${(e: Event) => {
              this._formTitle = (e.target as HTMLInputElement).value;
            }} />
        </div>

        <div class="field">
          <label for="mr-body">${this._t("reviews.bodyLabel", "Your Review")}</label>
          <textarea
            id="mr-body"
            required
            maxlength="5000"
            .value=${this._formBody}
            @input=${(e: Event) => {
              this._formBody = (e.target as HTMLTextAreaElement).value;
            }}></textarea>
        </div>

        ${summary.allowsPhotoUploads && summary.maxPhotosPerReview > 0
          ? html`
              <div class="field">
                <label for="mr-photos">
                  ${this._t(
                    "reviews.addPhotosLabel",
                    "Add Photos (up to {0}, max {1}MB each)",
                    summary.maxPhotosPerReview,
                    summary.maxPhotoSizeMb,
                  )}
                </label>
                <input
                  id="mr-photos"
                  type="file"
                  accept="image/jpeg,image/png,image/webp"
                  multiple
                  ?disabled=${this._isUploadingPhoto || this._uploadedPhotos.length >= summary.maxPhotosPerReview}
                  @change=${this._handlePhotoInput} />
                ${this._uploadedPhotos.length > 0
                  ? html`
                      <div class="upload-thumbs">
                        ${this._uploadedPhotos.map(
                          (p) => html`
                            <div class="upload-thumb">
                              <img src=${resolveSafeImageUrl(p.url) ?? ""} alt=${p.fileName} />
                              <button
                                type="button"
                                aria-label=${this._t("reviews.removePhoto", "Remove photo")}
                                @click=${() => this._removeUploadedPhoto(p.token)}>
                                ×
                              </button>
                            </div>
                          `,
                        )}
                      </div>
                    `
                  : nothing}
              </div>
            `
          : nothing}

        <input
          class="honeypot"
          tabindex="-1"
          autocomplete="off"
          name="website"
          aria-hidden="true"
          .value=${this._formWebsite}
          @input=${(e: Event) => {
            this._formWebsite = (e.target as HTMLInputElement).value;
          }} />

        ${this._formError ? html`<div class="notice notice--error" role="alert">${this._formError}</div>` : nothing}

        <button type="submit" class="btn-primary" ?disabled=${this._isSubmitting || this._isUploadingPhoto}>
          ${this._isSubmitting
            ? this._t("reviews.submitting", "Submitting...")
            : this._t("reviews.submitReview", "Submit Review")}
        </button>
      </form>
    `;
  }

  private _renderReviewCard(review: ProductReviewDto): unknown {
    const safePhotos = (review.photos ?? [])
      .map((p) => {
        const url = resolveSafeImageUrl(p.url);
        return url ? { ...p, url } : null;
      })
      .filter((p): p is ReviewPhotoDto => p !== null);

    const voted = this._votedReviews[review.id];

    return html`
      <article class="review-item" part="review">
        <div class="review-top">
          <div class="review-meta">
            ${this._renderStars(review.rating, 15)}
            <span class="author-name">${review.authorName}</span>
            ${review.isVerifiedBuyer
              ? html`<span class="verified-badge">✓ ${this._t("reviews.verifiedBuyer", "Verified Buyer")}</span>`
              : nothing}
            ${review.reviewerLocation
              ? html`<span class="location-tag">${review.reviewerLocation}</span>`
              : nothing}
            ${review.variantSummary
              ? html`<span class="variant-tag">${review.variantSummary}</span>`
              : nothing}
          </div>
          <time class="review-date" datetime=${review.dateReviewedUtc}>
            ${this._formatDate(review.dateReviewedUtc)}
          </time>
        </div>

        ${review.title ? html`<h3 class="review-title">${review.title}</h3>` : nothing}
        <p class="review-body">${review.body}</p>

        ${safePhotos.length > 0
          ? html`
              <div class="review-photos">
                ${safePhotos.map(
                  (photo, idx) => html`
                    <button
                      type="button"
                      class="gallery-thumb"
                      @click=${() => this._openLightbox(safePhotos, idx)}
                      aria-label=${photo.altText || this._t("reviews.viewPhoto", "View review photo")}>
                      <img src=${photo.url} alt=${photo.altText || ""} loading="lazy" />
                    </button>
                  `,
                )}
              </div>
            `
          : nothing}

        ${review.merchantReply
          ? html`
              <div class="merchant-reply" part="merchant-reply">
                <div class="merchant-reply-header">
                  ${review.merchantReplyAuthorName
                    ? this._t("reviews.merchantReplyBy", "Reply from {0}", review.merchantReplyAuthorName)
                    : this._t("reviews.merchantReplyHeading", "Store Reply")}
                </div>
                <div>${review.merchantReply}</div>
              </div>
            `
          : nothing}

        ${this._summary?.allowsSubmissions
          ? html`
              <div class="review-footer">
                <span>${this._t("reviews.wasHelpful", "Was this helpful?")}</span>
                <button
                  type="button"
                  class="vote-btn ${voted === true ? "voted" : ""}"
                  @click=${() => this._handleVote(review, true)}>
                  ${this._t("reviews.helpfulYes", "Yes")} (${review.helpfulYesCount})
                </button>
                <button
                  type="button"
                  class="vote-btn ${voted === false ? "voted" : ""}"
                  @click=${() => this._handleVote(review, false)}>
                  ${this._t("reviews.helpfulNo", "No")} (${review.helpfulNoCount})
                </button>
              </div>
            `
          : nothing}
      </article>
    `;
  }
}

defineCustomElement("merchello-product-reviews", MerchelloProductReviewsElement);

declare global {
  interface HTMLElementTagNameMap {
    "merchello-product-reviews": MerchelloProductReviewsElement;
  }
}
