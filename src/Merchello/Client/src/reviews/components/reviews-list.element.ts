import { LitElement, html, css, nothing, customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { UMB_MODAL_MANAGER_CONTEXT, UMB_CONFIRM_MODAL } from "@umbraco-cms/backoffice/modal";
import type { UmbModalManagerContext } from "@umbraco-cms/backoffice/modal";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import { MerchelloApi } from "@api/merchello-api.js";
import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import { MerchelloPermissionsController } from "@permissions/controllers/permissions.controller.js";
import { MERCHELLO_STORE_CHANGED_EVENT } from "@stores/services/active-store.store.js";
import { collectionLayoutStyles } from "@shared/styles/collection-layout.styles.js";
import { formatNumber } from "@shared/utils/formatting.js";
import { localizeTerm, getActiveBackofficeLocale } from "@localization/utils/localize.js";
import {
  REVIEW_STATUS,
  type ReviewAdminDto,
  type ReviewAdminPageDto,
  type ReviewStatusValue,
  type StoreReviewSummaryDto,
} from "@reviews/types/review.types.js";
import { MERCHELLO_REVIEW_DETAIL_MODAL } from "@reviews/modals/review-detail-modal.token.js";
import "@shared/components/merchello-empty-state.element.js";
import "@shared/components/pagination.element.js";

type StatusTab = "all" | "pending" | "approved" | "rejected" | "spam";

@customElement("merchello-reviews-list")
export class MerchelloReviewsListElement extends UmbElementMixin(LitElement) {
  @state() private _summary: StoreReviewSummaryDto | null = null;
  @state() private _page: ReviewAdminPageDto | null = null;
  @state() private _isLoading = true;
  @state() private _errorMessage: string | null = null;
  @state() private _activeStatusTab: StatusTab = "all";
  @state() private _search = "";
  @state() private _ratingFilter = "";
  @state() private _currentPage = 1;
  @state() private _selectedIds: string[] = [];
  @state() private _isBusy = false;

  #permissions = new MerchelloPermissionsController(this);
  #modalManager?: UmbModalManagerContext;
  #notificationContext?: UmbNotificationContext;
  #loadSeq = 0;

  constructor() {
    super();
    this.consumeContext(UMB_MODAL_MANAGER_CONTEXT, (ctx) => {
      this.#modalManager = ctx;
    });
    this.consumeContext(UMB_NOTIFICATION_CONTEXT, (ctx) => {
      this.#notificationContext = ctx;
    });
  }

  override connectedCallback(): void {
    super.connectedCallback();
    window.addEventListener(MERCHELLO_STORE_CHANGED_EVENT, this._onStoreChanged);
    void this._loadData();
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    window.removeEventListener(MERCHELLO_STORE_CHANGED_EVENT, this._onStoreChanged);
  }

  private readonly _onStoreChanged = (): void => {
    this._currentPage = 1;
    this._selectedIds = [];
    void this._loadData();
  };

  private get _canWrite(): boolean {
    return this.#permissions.has(MERCHELLO_PERMISSIONS.reviewsWrite);
  }

  private _tabToStatus(tab: StatusTab): ReviewStatusValue | undefined {
    switch (tab) {
      case "pending":
        return REVIEW_STATUS.Pending;
      case "approved":
        return REVIEW_STATUS.Approved;
      case "rejected":
        return REVIEW_STATUS.Rejected;
      case "spam":
        return REVIEW_STATUS.Spam;
      default:
        return undefined;
    }
  }

  private async _loadData(): Promise<void> {
    const seq = ++this.#loadSeq;
    this._isLoading = true;
    this._errorMessage = null;

    const [summaryRes, listRes] = await Promise.all([
      MerchelloApi.getReviewsSummary(),
      MerchelloApi.getReviews({
        status: this._tabToStatus(this._activeStatusTab),
        search: this._search.trim() || undefined,
        rating: this._ratingFilter ? Number(this._ratingFilter) : undefined,
        page: this._currentPage,
        pageSize: 25,
      }),
    ]);

    if (seq !== this.#loadSeq) return;
    this._isLoading = false;

    if (summaryRes.data) {
      this._summary = summaryRes.data;
    }
    if (listRes.error) {
      this._errorMessage = listRes.error.message;
      return;
    }
    this._page = listRes.data ?? null;
    this._selectedIds = [];
  }

  private _selectTab(tab: StatusTab): void {
    this._activeStatusTab = tab;
    this._currentPage = 1;
    void this._loadData();
  }

  private _onSearchInput(e: Event): void {
    this._search = (e.target as HTMLInputElement).value;
    this._currentPage = 1;
    void this._loadData();
  }

  private _onRatingFilterChange(e: Event): void {
    this._ratingFilter = (e.target as HTMLSelectElement).value;
    this._currentPage = 1;
    void this._loadData();
  }

  private _toggleSelectAll(e: Event): void {
    const checked = (e.target as HTMLInputElement).checked;
    this._selectedIds = checked && this._page ? this._page.items.map((r) => r.id) : [];
  }

  private _toggleSelectRow(id: string, e: Event): void {
    e.stopPropagation();
    const checked = (e.target as HTMLInputElement).checked;
    this._selectedIds = checked
      ? [...this._selectedIds, id]
      : this._selectedIds.filter((x) => x !== id);
  }

  private async _bulkModerate(status: ReviewStatusValue): Promise<void> {
    if (this._selectedIds.length === 0 || this._isBusy) return;
    this._isBusy = true;
    const { error } = await MerchelloApi.bulkModerateReviews(this._selectedIds, status);
    this._isBusy = false;

    if (error) {
      this.#notificationContext?.peek("danger", { data: { message: error.message } });
      return;
    }

    this.#notificationContext?.peek("positive", {
      data: { message: localizeTerm(this, "merchelloReviews_bulkUpdated", "Selected reviews updated.") },
    });
    await this._loadData();
  }

  private async _bulkDelete(): Promise<void> {
    if (this._selectedIds.length === 0 || this._isBusy || !this.#modalManager) return;

    const confirm = this.#modalManager.open(this, UMB_CONFIRM_MODAL, {
      data: {
        headline: localizeTerm(this, "merchelloReviews_deleteConfirmHeadline", "Delete selected reviews"),
        content: localizeTerm(
          this,
          "merchelloReviews_deleteConfirmContent",
          "Permanently delete %0% selected review(s)? This cannot be undone.",
          this._selectedIds.length,
        ),
        color: "danger",
        confirmLabel: localizeTerm(this, "merchelloReviews_delete", "Delete"),
      },
    });

    try {
      await confirm.onSubmit();
    } catch {
      return;
    }

    this._isBusy = true;
    const { error } = await MerchelloApi.bulkDeleteReviews(this._selectedIds);
    this._isBusy = false;

    if (error) {
      this.#notificationContext?.peek("danger", { data: { message: error.message } });
      return;
    }

    this.#notificationContext?.peek("positive", {
      data: { message: localizeTerm(this, "merchelloReviews_bulkDeleted", "Selected reviews deleted.") },
    });
    await this._loadData();
  }

  private async _openDetailModal(review: ReviewAdminDto): Promise<void> {
    if (!this.#modalManager) return;
    const modal = this.#modalManager.open(this, MERCHELLO_REVIEW_DETAIL_MODAL, {
      data: { review, canWrite: this._canWrite },
    });
    try {
      const value = await modal.onSubmit();
      if (value?.changed) {
        await this._loadData();
      }
    } catch {
      // Dismissed
    }
  }

  private _formatDate(iso: string): string {
    try {
      return new Intl.DateTimeFormat(getActiveBackofficeLocale(), {
        dateStyle: "medium",
      }).format(new Date(iso));
    } catch {
      return iso.slice(0, 10);
    }
  }

  override render(): unknown {
    const items = this._page?.items ?? [];
    const allSelected = items.length > 0 && this._selectedIds.length === items.length;
    const indeterminate = this._selectedIds.length > 0 && this._selectedIds.length < items.length;

    return html`
      <umb-body-layout header-fit-height main-no-padding>
        <div class="content-container">
          ${this._summary ? this._renderKpis(this._summary) : nothing}

          <div class="filters">
            <uui-tab-group class="status-tabs">
              ${(
                [
                  ["all", localizeTerm(this, "merchelloReviews_tabAll", "All"), this._summary?.totalReviews],
                  ["pending", localizeTerm(this, "merchelloReviews_tabPending", "Pending"), this._summary?.pendingCount],
                  ["approved", localizeTerm(this, "merchelloReviews_tabApproved", "Approved"), this._summary?.approvedCount],
                  ["rejected", localizeTerm(this, "merchelloReviews_tabRejected", "Rejected"), this._summary?.rejectedCount],
                  ["spam", localizeTerm(this, "merchelloReviews_tabSpam", "Spam"), this._summary?.spamCount],
                ] as Array<[StatusTab, string, number | undefined]>
              ).map(
                ([key, label, count]) => html`
                  <uui-tab
                    label=${label}
                    ?active=${this._activeStatusTab === key}
                    @click=${() => this._selectTab(key)}>
                    ${label}${count !== undefined ? ` (${count})` : ""}
                  </uui-tab>
                `,
              )}
            </uui-tab-group>

            <div class="filters-top">
              <div class="search-box">
                <uui-input
                  type="search"
                  label=${localizeTerm(this, "merchelloReviews_searchLabel", "Search reviews")}
                  placeholder=${localizeTerm(this, "merchelloReviews_searchPlaceholder", "Search product, reviewer, email, or text...")}
                  .value=${this._search}
                  @input=${this._onSearchInput}>
                </uui-input>
              </div>

              <div class="header-actions">
                <uui-select
                  label=${localizeTerm(this, "merchelloReviews_ratingFilter", "Filter by rating")}
                  .options=${[
                    { name: localizeTerm(this, "merchelloReviews_allRatings", "All ratings"), value: "", selected: this._ratingFilter === "" },
                    { name: "5 ★", value: "5", selected: this._ratingFilter === "5" },
                    { name: "4 ★", value: "4", selected: this._ratingFilter === "4" },
                    { name: "3 ★", value: "3", selected: this._ratingFilter === "3" },
                    { name: "2 ★", value: "2", selected: this._ratingFilter === "2" },
                    { name: "1 ★", value: "1", selected: this._ratingFilter === "1" },
                  ]}
                  @change=${this._onRatingFilterChange}>
                </uui-select>
              </div>
            </div>

            ${this._canWrite && this._selectedIds.length > 0
              ? html`
                  <div class="bulk-bar">
                    <span>${localizeTerm(this, "merchelloReviews_selectedCount", "%0% selected", this._selectedIds.length)}</span>
                    <uui-button
                      look="primary"
                      color="positive"
                      compact
                      label=${localizeTerm(this, "merchelloReviews_approve", "Approve")}
                      ?disabled=${this._isBusy}
                      @click=${() => this._bulkModerate(REVIEW_STATUS.Approved)}>
                      ${localizeTerm(this, "merchelloReviews_approve", "Approve")}
                    </uui-button>
                    <uui-button
                      look="outline"
                      color="warning"
                      compact
                      label=${localizeTerm(this, "merchelloReviews_reject", "Reject")}
                      ?disabled=${this._isBusy}
                      @click=${() => this._bulkModerate(REVIEW_STATUS.Rejected)}>
                      ${localizeTerm(this, "merchelloReviews_reject", "Reject")}
                    </uui-button>
                    <uui-button
                      look="outline"
                      color="danger"
                      compact
                      label=${localizeTerm(this, "merchelloReviews_delete", "Delete")}
                      ?disabled=${this._isBusy}
                      @click=${this._bulkDelete}>
                      ${localizeTerm(this, "merchelloReviews_delete", "Delete")}
                    </uui-button>
                  </div>
                `
              : nothing}
          </div>

          ${this._errorMessage
            ? html`<div class="error-banner">${this._errorMessage}</div>`
            : this._isLoading
              ? html`<div class="loading"><uui-loader></uui-loader></div>`
              : items.length === 0
                ? html`
                    <merchello-empty-state
                      icon="icon-rate"
                      headline=${localizeTerm(this, "merchelloReviews_emptyHeadline", "No reviews found")}
                      message=${localizeTerm(this, "merchelloReviews_emptyMessage", "Customer reviews submitted on your storefront or imported via DataSync will appear here.")}>
                    </merchello-empty-state>
                  `
                : html`
                    <uui-table class="reviews-table">
                      <uui-table-head>
                        ${this._canWrite
                          ? html`
                              <uui-table-head-cell style="width:42px;">
                                <uui-checkbox
                                  aria-label=${localizeTerm(this, "merchelloReviews_selectAll", "Select all reviews")}
                                  .checked=${allSelected}
                                  .indeterminate=${indeterminate}
                                  @change=${this._toggleSelectAll}>
                                </uui-checkbox>
                              </uui-table-head-cell>
                            `
                          : nothing}
                        <uui-table-head-cell>${localizeTerm(this, "merchelloReviews_colProduct", "Product")}</uui-table-head-cell>
                        <uui-table-head-cell>${localizeTerm(this, "merchelloReviews_colRating", "Rating")}</uui-table-head-cell>
                        <uui-table-head-cell>${localizeTerm(this, "merchelloReviews_colReview", "Review")}</uui-table-head-cell>
                        <uui-table-head-cell>${localizeTerm(this, "merchelloReviews_colReviewer", "Reviewer")}</uui-table-head-cell>
                        <uui-table-head-cell>${localizeTerm(this, "merchelloReviews_colStatus", "Status")}</uui-table-head-cell>
                        <uui-table-head-cell>${localizeTerm(this, "merchelloReviews_colDate", "Date")}</uui-table-head-cell>
                      </uui-table-head>
                      ${items.map((review) => {
                        const selected = this._selectedIds.includes(review.id);
                        return html`
                          <uui-table-row
                            class="clickable-row"
                            tabindex="0"
                            @click=${() => this._openDetailModal(review)}
                            @keydown=${(e: KeyboardEvent) => {
                              if (e.key === "Enter" || e.key === " ") {
                                e.preventDefault();
                                void this._openDetailModal(review);
                              }
                            }}>
                            ${this._canWrite
                              ? html`
                                  <uui-table-cell @click=${(e: Event) => e.stopPropagation()}>
                                    <uui-checkbox
                                      aria-label=${localizeTerm(this, "merchelloReviews_selectRow", "Select review by %0%", review.authorName)}
                                      .checked=${selected}
                                      @change=${(e: Event) => this._toggleSelectRow(review.id, e)}>
                                    </uui-checkbox>
                                  </uui-table-cell>
                                `
                              : nothing}
                            <uui-table-cell>
                              <div class="product-name">${review.productName}</div>
                              ${review.variantSummary ? html`<div class="sub-text">${review.variantSummary}</div>` : nothing}
                            </uui-table-cell>
                            <uui-table-cell>
                              <span class="stars" aria-label="${review.rating} / 5">${"★".repeat(review.rating)}${"☆".repeat(5 - review.rating)}</span>
                            </uui-table-cell>
                            <uui-table-cell>
                              ${review.title ? html`<div class="review-headline">${review.title}</div>` : nothing}
                              <div class="review-snippet">${review.body}</div>
                              <div class="badges-inline">
                                ${review.photos.length > 0
                                  ? html`<span class="meta-pill">📷 ${review.photos.length}</span>`
                                  : nothing}
                                ${review.merchantReply
                                  ? html`<span class="meta-pill">↩ ${localizeTerm(this, "merchelloReviews_replied", "Replied")}</span>`
                                  : nothing}
                              </div>
                            </uui-table-cell>
                            <uui-table-cell>
                              <div>${review.authorName}</div>
                              ${review.isVerifiedBuyer
                                ? html`<div class="verified-text">✓ ${localizeTerm(this, "merchelloReviews_verifiedBuyer", "Verified Buyer")}</div>`
                                : nothing}
                            </uui-table-cell>
                            <uui-table-cell>
                              <span class="status-pill status-pill--${review.statusCssClass}">${review.statusLabel}</span>
                            </uui-table-cell>
                            <uui-table-cell class="tabular-nums">${this._formatDate(review.dateReviewedUtc)}</uui-table-cell>
                          </uui-table-row>
                        `;
                      })}
                    </uui-table>

                    ${this._page && this._page.totalPages > 1
                      ? html`
                          <merchello-pagination
                            .state=${{
                              page: this._page.pageIndex,
                              pageSize: 25,
                              totalItems: this._page.totalItems,
                              totalPages: this._page.totalPages,
                            }}
                            @page-change=${(e: CustomEvent<{ page: number }>) => {
                              this._currentPage = e.detail.page;
                              void this._loadData();
                            }}>
                          </merchello-pagination>
                        `
                      : nothing}
                  `}
        </div>
      </umb-body-layout>
    `;
  }

  private _renderKpis(summary: StoreReviewSummaryDto): unknown {
    return html`
      <div class="kpi-grid">
        <uui-box>
          <div class="kpi-label">${localizeTerm(this, "merchelloReviews_kpiStoreRating", "Store Rating")}</div>
          <div class="kpi-value tabular-nums">${summary.approvedCount > 0 ? formatNumber(summary.averageRating, 1) : "—"} ★</div>
        </uui-box>
        <uui-box>
          <div class="kpi-label">${localizeTerm(this, "merchelloReviews_kpiTotalReviews", "Total Reviews")}</div>
          <div class="kpi-value tabular-nums">${formatNumber(summary.totalReviews, 0)}</div>
        </uui-box>
        <uui-box>
          <div class="kpi-label">${localizeTerm(this, "merchelloReviews_kpiPending", "Pending Moderation")}</div>
          <div class="kpi-value tabular-nums">${formatNumber(summary.pendingCount, 0)}</div>
        </uui-box>
        <uui-box>
          <div class="kpi-label">${localizeTerm(this, "merchelloReviews_kpiVerified", "Verified Buyers")}</div>
          <div class="kpi-value tabular-nums">${formatNumber(summary.verifiedPercent, 1)}%</div>
        </uui-box>
      </div>
    `;
  }

  static override readonly styles = [
    collectionLayoutStyles,
    css`
      .content-container {
        padding: var(--uui-size-layout-1);
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-4);
      }

      .kpi-grid {
        display: grid;
        grid-template-columns: repeat(4, minmax(0, 1fr));
        gap: var(--uui-size-space-4);
      }

      @media (max-width: 960px) {
        .kpi-grid {
          grid-template-columns: repeat(2, minmax(0, 1fr));
        }
      }

      @media (max-width: 520px) {
        .kpi-grid {
          grid-template-columns: 1fr;
        }
      }

      .kpi-label {
        font-size: 0.82rem;
        color: var(--uui-color-text-alt);
        margin-bottom: var(--uui-size-space-1);
      }

      .kpi-value {
        font-size: 1.5rem;
        font-weight: 700;
      }

      .tabular-nums {
        font-variant-numeric: tabular-nums;
      }

      .bulk-bar {
        display: flex;
        flex-wrap: wrap;
        align-items: center;
        gap: var(--uui-size-space-3);
        padding: var(--uui-size-space-3) var(--uui-size-space-4);
        background: var(--uui-color-surface-alt);
        border-radius: var(--uui-border-radius);
      }

      .reviews-table {
        font-variant-numeric: tabular-nums;
      }

      .clickable-row {
        cursor: pointer;
      }

      .clickable-row:focus-visible {
        outline: 2px solid var(--uui-color-selected);
        outline-offset: -2px;
      }

      .product-name {
        font-weight: 600;
      }

      .sub-text {
        font-size: 0.8rem;
        color: var(--uui-color-text-alt);
      }

      .stars {
        color: #d97706;
        white-space: nowrap;
      }

      .review-headline {
        font-weight: 600;
        margin-bottom: 2px;
      }

      .review-snippet {
        color: var(--uui-color-text-alt);
        max-width: 380px;
        overflow: hidden;
        text-overflow: ellipsis;
        white-space: nowrap;
      }

      .badges-inline {
        display: flex;
        gap: var(--uui-size-space-2);
        margin-top: 4px;
      }

      .meta-pill {
        font-size: 0.75rem;
        color: var(--uui-color-text-alt);
        background: var(--uui-color-surface-alt);
        padding: 1px 6px;
        border-radius: 4px;
      }

      .verified-text {
        font-size: 0.78rem;
        font-weight: 600;
        color: var(--uui-color-positive);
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

      .loading {
        display: flex;
        justify-content: center;
        padding: var(--uui-size-space-6);
      }

      .error-banner {
        padding: var(--uui-size-space-4);
        background: color-mix(in srgb, var(--uui-color-danger) 12%, transparent);
        color: var(--uui-color-danger);
        border-radius: var(--uui-border-radius);
      }
    `,
  ];
}

export default MerchelloReviewsListElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-reviews-list": MerchelloReviewsListElement;
  }
}
