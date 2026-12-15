import { html, css, nothing, customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbModalBaseElement } from "@umbraco-cms/backoffice/modal";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import { MerchelloApi } from "@api/merchello-api.js";
import { modalLayoutStyles } from "@shared/styles/modal-layout.styles.js";
import { getSafeHttpOrRelativeUrl } from "@shared/utils/formatting.js";
import { REVIEW_STATUS, type ReviewAdminDto, type ReviewStatusValue } from "@reviews/types/review.types.js";
import type { ReviewDetailModalData, ReviewDetailModalValue } from "@reviews/modals/review-detail-modal.token.js";
import { localizeTerm, getActiveBackofficeLocale } from "@localization/utils/localize.js";

@customElement("merchello-review-detail-modal")
export class MerchelloReviewDetailModalElement extends UmbModalBaseElement<
  ReviewDetailModalData,
  ReviewDetailModalValue
> {
  @state() private _review: ReviewAdminDto | null = null;
  @state() private _replyText = "";
  @state() private _isSaving = false;
  @state() private _changed = false;

  #notificationContext?: UmbNotificationContext;

  constructor() {
    super();
    this.consumeContext(UMB_NOTIFICATION_CONTEXT, (ctx) => {
      this.#notificationContext = ctx;
    });
  }

  override connectedCallback(): void {
    super.connectedCallback();
    if (this.data?.review) {
      this._review = { ...this.data.review };
      this._replyText = this.data.review.merchantReply ?? "";
    }
  }

  private async _moderate(status: ReviewStatusValue): Promise<void> {
    if (!this._review || this._isSaving) return;
    this._isSaving = true;
    const { data, error } = await MerchelloApi.moderateReview(this._review.id, status);
    if (!this.isConnected) return;
    this._isSaving = false;

    if (error || !data) {
      this.#notificationContext?.peek("danger", {
        data: { message: error?.message ?? localizeTerm(this, "merchelloReviews_moderateError", "Failed to update review status.") },
      });
      return;
    }

    this._review = data;
    this._changed = true;
    this.#notificationContext?.peek("positive", {
      data: { message: localizeTerm(this, "merchelloReviews_statusUpdated", "Review status updated.") },
    });
  }

  private async _saveReply(): Promise<void> {
    if (!this._review || this._isSaving) return;
    this._isSaving = true;
    const { data, error } = await MerchelloApi.saveReviewReply(this._review.id, {
      reply: this._replyText.trim() || null,
    });
    if (!this.isConnected) return;
    this._isSaving = false;

    if (error || !data) {
      this.#notificationContext?.peek("danger", {
        data: { message: error?.message ?? localizeTerm(this, "merchelloReviews_replyError", "Failed to save merchant reply.") },
      });
      return;
    }

    this._review = data;
    this._replyText = data.merchantReply ?? "";
    this._changed = true;
    this.#notificationContext?.peek("positive", {
      data: { message: localizeTerm(this, "merchelloReviews_replySaved", "Merchant reply saved.") },
    });
  }

  private async _deleteReview(): Promise<void> {
    if (!this._review || this._isSaving) return;
    this._isSaving = true;
    const { error } = await MerchelloApi.deleteReview(this._review.id);
    if (!this.isConnected) return;
    this._isSaving = false;

    if (error) {
      this.#notificationContext?.peek("danger", {
        data: { message: error.message },
      });
      return;
    }

    this.#notificationContext?.peek("positive", {
      data: { message: localizeTerm(this, "merchelloReviews_deleted", "Review deleted.") },
    });
    this.value = { changed: true };
    this._submitModal();
  }

  private _close(): void {
    this.value = { changed: this._changed };
    this._submitModal();
  }

  private _formatDate(iso?: string | null): string {
    if (!iso) return "";
    try {
      return new Intl.DateTimeFormat(getActiveBackofficeLocale(), {
        dateStyle: "medium",
        timeStyle: "short",
      }).format(new Date(iso));
    } catch {
      return iso;
    }
  }

  override render(): unknown {
    const review = this._review;
    const canWrite = Boolean(this.data?.canWrite);

    if (!review) {
      return nothing;
    }

    const safePhotos = review.photos
      .map((photo) => ({ photo, safeUrl: getSafeHttpOrRelativeUrl(photo.url) }))
      .filter((entry): entry is { photo: ReviewAdminDto["photos"][number]; safeUrl: string } => entry.safeUrl !== null);

    return html`
      <umb-body-layout headline=${localizeTerm(this, "merchelloReviews_detailHeadline", "Review Details")}>
        <div id="main">
          <uui-box headline=${review.productName || localizeTerm(this, "merchelloReviews_product", "Product")}>
            <div class="meta-grid">
              <div class="rating-row">
                <span class="stars" aria-label="${review.rating} / 5">${"★".repeat(review.rating)}${"☆".repeat(5 - review.rating)}</span>
                <span class="status-pill status-pill--${review.statusCssClass}">${review.statusLabel}</span>
                ${review.isVerifiedBuyer
                  ? html`<span class="verified-chip">✓ ${localizeTerm(this, "merchelloReviews_verifiedBuyer", "Verified Buyer")}</span>`
                  : nothing}
              </div>

              <div class="meta-line">
                <strong>${review.authorName}</strong>
                ${review.authorEmail ? html`<span>(${review.authorEmail})</span>` : nothing}
                ${review.reviewerLocation ? html`<span>· ${review.reviewerLocation}</span>` : nothing}
              </div>

              <div class="meta-sub">
                ${this._formatDate(review.dateReviewedUtc)}
                ${review.variantSummary ? html` · ${review.variantSummary}` : nothing}
              </div>
            </div>

            ${review.title ? html`<h4 class="review-title">${review.title}</h4>` : nothing}
            <p class="review-body">${review.body}</p>

            ${safePhotos.length > 0
              ? html`
                  <div class="photo-grid">
                    ${safePhotos.map(
                      ({ photo, safeUrl }) => html`
                        <a href=${safeUrl} target="_blank" rel="noopener noreferrer" class="photo-link">
                          <img src=${safeUrl} alt=${photo.altText || ""} />
                        </a>
                      `,
                    )}
                  </div>
                `
              : nothing}
          </uui-box>

          ${canWrite
            ? html`
                <uui-box headline=${localizeTerm(this, "merchelloReviews_moderation", "Moderation")}>
                  <div class="action-row">
                    <uui-button
                      look=${review.status === REVIEW_STATUS.Approved ? "primary" : "outline"}
                      color="positive"
                      label=${localizeTerm(this, "merchelloReviews_approve", "Approve")}
                      ?disabled=${this._isSaving}
                      @click=${() => this._moderate(REVIEW_STATUS.Approved)}>
                      ${localizeTerm(this, "merchelloReviews_approve", "Approve")}
                    </uui-button>
                    <uui-button
                      look=${review.status === REVIEW_STATUS.Rejected ? "primary" : "outline"}
                      color="warning"
                      label=${localizeTerm(this, "merchelloReviews_reject", "Reject")}
                      ?disabled=${this._isSaving}
                      @click=${() => this._moderate(REVIEW_STATUS.Rejected)}>
                      ${localizeTerm(this, "merchelloReviews_reject", "Reject")}
                    </uui-button>
                    <uui-button
                      look=${review.status === REVIEW_STATUS.Spam ? "primary" : "outline"}
                      color="danger"
                      label=${localizeTerm(this, "merchelloReviews_markSpam", "Mark as Spam")}
                      ?disabled=${this._isSaving}
                      @click=${() => this._moderate(REVIEW_STATUS.Spam)}>
                      ${localizeTerm(this, "merchelloReviews_markSpam", "Mark as Spam")}
                    </uui-button>
                    <uui-button
                      look="outline"
                      color="danger"
                      label=${localizeTerm(this, "merchelloReviews_delete", "Delete")}
                      ?disabled=${this._isSaving}
                      @click=${this._deleteReview}>
                      ${localizeTerm(this, "merchelloReviews_delete", "Delete")}
                    </uui-button>
                  </div>
                </uui-box>

                <uui-box headline=${localizeTerm(this, "merchelloReviews_merchantReply", "Merchant Reply")}>
                  <uui-form-layout-item>
                    <uui-label slot="label" for="merchant-reply-input">
                      ${localizeTerm(this, "merchelloReviews_publicResponse", "Public response shown beneath this review")}
                    </uui-label>
                    <uui-textarea
                      id="merchant-reply-input"
                      label=${localizeTerm(this, "merchelloReviews_merchantReply", "Merchant Reply")}
                      .value=${this._replyText}
                      @input=${(e: Event) => {
                        this._replyText = (e.target as HTMLTextAreaElement).value;
                      }}>
                    </uui-textarea>
                  </uui-form-layout-item>
                  <div class="reply-actions">
                    <uui-button
                      look="primary"
                      color="positive"
                      label=${localizeTerm(this, "merchelloReviews_saveReply", "Save Reply")}
                      ?disabled=${this._isSaving}
                      @click=${this._saveReply}>
                      ${localizeTerm(this, "merchelloReviews_saveReply", "Save Reply")}
                    </uui-button>
                  </div>
                </uui-box>
              `
            : nothing}
        </div>

        <div slot="actions">
          <uui-button
            look="secondary"
            label=${localizeTerm(this, "merchelloReviews_close", "Close")}
            @click=${this._close}>
            ${localizeTerm(this, "merchelloReviews_close", "Close")}
          </uui-button>
        </div>
      </umb-body-layout>
    `;
  }

  static override readonly styles = [
    modalLayoutStyles,
    css`
      .meta-grid {
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-2);
        margin-bottom: var(--uui-size-space-4);
      }

      .rating-row {
        display: flex;
        flex-wrap: wrap;
        align-items: center;
        gap: var(--uui-size-space-3);
      }

      .stars {
        color: #d97706;
        font-size: 1.15rem;
        letter-spacing: 1px;
      }

      .status-pill {
        display: inline-flex;
        align-items: center;
        padding: 2px 10px;
        border-radius: 999px;
        font-size: 0.78rem;
        font-weight: 600;
      }

      .status-pill--positive {
        background: var(--uui-color-positive);
        color: var(--uui-color-positive-contrast);
      }

      .status-pill--warning {
        background: var(--merchello-color-warning-status-background, #8a6500);
        color: #ffffff;
      }

      .status-pill--cancelled {
        background: var(--uui-color-danger);
        color: var(--uui-color-danger-contrast);
      }

      .verified-chip {
        font-size: 0.78rem;
        font-weight: 600;
        color: var(--uui-color-positive);
      }

      .meta-line {
        display: flex;
        flex-wrap: wrap;
        gap: var(--uui-size-space-2);
        font-size: 0.9rem;
      }

      .meta-sub {
        font-size: 0.82rem;
        color: var(--uui-color-text-alt);
      }

      .review-title {
        margin: 0 0 var(--uui-size-space-2);
        font-size: 1rem;
      }

      .review-body {
        margin: 0;
        white-space: pre-line;
      }

      .photo-grid {
        display: flex;
        flex-wrap: wrap;
        gap: var(--uui-size-space-2);
        margin-top: var(--uui-size-space-4);
      }

      .photo-link img {
        width: 84px;
        height: 84px;
        object-fit: cover;
        border-radius: var(--uui-border-radius);
        border: 1px solid var(--uui-color-border);
      }

      .action-row {
        display: flex;
        flex-wrap: wrap;
        gap: var(--uui-size-space-2);
      }

      .reply-actions {
        margin-top: var(--uui-size-space-3);
        display: flex;
        justify-content: flex-end;
      }
    `,
  ];
}

export default MerchelloReviewDetailModalElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-review-detail-modal": MerchelloReviewDetailModalElement;
  }
}
