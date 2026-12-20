import { LitElement, html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import type { PropertyValues } from "@umbraco-cms/backoffice/external/lit";
import { customElement, property, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { UMB_MODAL_MANAGER_CONTEXT, UMB_CONFIRM_MODAL } from "@umbraco-cms/backoffice/modal";
import type { UmbModalManagerContext } from "@umbraco-cms/backoffice/modal";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import { MerchelloApi } from "@api/merchello-api.js";
import type {
  ProductUrlHistoryItemDto,
  UrlRedirectDto,
  UrlRedirectListItemDto,
} from "@products/types/product-seo.types.js";
import { MERCHELLO_URL_REDIRECT_MODAL } from "@products/modals/url-redirect-modal.token.js";
import { badgeStyles } from "@shared/styles/badge.styles.js";
import { merchelloTableStyles } from "@shared/styles/table.styles.js";
import { formatRelativeDate } from "@shared/utils/formatting.js";
import { triggerBlobDownload } from "@shared/utils/file-download.js";
import {
  ALL_STORES_TOKEN,
  getActiveStoreId,
  MERCHELLO_STORE_CHANGED_EVENT,
} from "@stores/services/active-store.store.js";
import { localizeTerm } from "@localization/utils/localize.js";
import type { PaginationState, PageChangeEventDetail } from "@shared/types/pagination.types.js";
import "@shared/components/merchello-empty-state.element.js";
import "@shared/components/pagination.element.js";

export interface PendingUrlCountChangeDetail {
  pendingCount: number;
}

function isResolutionPending(value: ProductUrlHistoryItemDto["resolution"]): boolean {
  return value === 0 || String(value).toLowerCase() === "pending";
}

function isResolutionActive(value: ProductUrlHistoryItemDto["resolution"]): boolean {
  return value === 10 || String(value).toLowerCase() === "redirectactive";
}

/**
 * Product SEO tab panel displaying URL change flags, immutable change history,
 * opt-in 301/302 redirect activation/dismissal, and active redirects linked to the product.
 */
@customElement("merchello-product-url-history-panel")
export class MerchelloProductUrlHistoryPanelElement extends UmbElementMixin(LitElement) {
  @property({ type: String }) productRootId = "";
  @property({ type: String }) productName = "";
  @property({ type: String }) currentRootUrl: string | null = null;
  @property({ type: Boolean }) canWrite = false;
  @property({ type: Number }) refreshToken = 0;

  @state() private _history: ProductUrlHistoryItemDto[] = [];
  @state() private _redirects: UrlRedirectListItemDto[] = [];
  @state() private _redirectsPage = 1;
  @state() private _redirectsTotalItems = 0;
  @state() private _redirectsTotalPages = 0;
  @state() private _isLoading = false;
  @state() private _errorMessage: string | null = null;
  @state() private _busyIds = new Set<string>();
  @state() private _isDismissingAll = false;
  @state() private _isExporting = false;
  @state() private _isAllStores = false;

  private readonly _redirectsPageSize = 25;

  #modalManager?: UmbModalManagerContext;
  #notificationContext?: UmbNotificationContext;
  #isConnected = false;
  #loadRequestId = 0;

  constructor() {
    super();
    this.consumeContext(UMB_MODAL_MANAGER_CONTEXT, (ctx) => {
      this.#modalManager = ctx;
    });
    this.consumeContext(UMB_NOTIFICATION_CONTEXT, (ctx) => {
      this.#notificationContext = ctx;
    });
  }

  #handleStoreChanged = (): void => {
    this._syncStoreScope();
    this._redirectsPage = 1;
    if (this.productRootId) {
      void this._loadData();
    }
  };

  override connectedCallback(): void {
    super.connectedCallback();
    this.#isConnected = true;
    this._syncStoreScope();
    window.addEventListener(MERCHELLO_STORE_CHANGED_EVENT, this.#handleStoreChanged);
    if (this.hasUpdated && this.productRootId) {
      void this._loadData();
    }
  }

  override disconnectedCallback(): void {
    this.#isConnected = false;
    window.removeEventListener(MERCHELLO_STORE_CHANGED_EVENT, this.#handleStoreChanged);
    super.disconnectedCallback();
  }

  protected override updated(changedProperties: PropertyValues): void {
    super.updated(changedProperties);
    if (
      (changedProperties.has("productRootId") || changedProperties.has("refreshToken")) &&
      this.productRootId
    ) {
      if (changedProperties.has("productRootId")) {
        this._redirectsPage = 1;
      }
      void this._loadData();
    }
  }

  private _syncStoreScope(): void {
    this._isAllStores = (getActiveStoreId() ?? "").toLowerCase() === ALL_STORES_TOKEN;
  }

  private _emitPendingCount(history: ProductUrlHistoryItemDto[]): void {
    const pendingCount = history.filter((item) => isResolutionPending(item.resolution)).length;
    this.dispatchEvent(
      new CustomEvent<PendingUrlCountChangeDetail>("pending-count-change", {
        detail: { pendingCount },
        bubbles: true,
        composed: true,
      }),
    );
  }

  private async _loadData(): Promise<void> {
    if (!this.productRootId) return;

    const requestId = ++this.#loadRequestId;
    this._isLoading = true;
    this._errorMessage = null;

    const [historyResult, redirectsResult] = await Promise.all([
      MerchelloApi.getProductUrlHistory(this.productRootId),
      MerchelloApi.queryUrlRedirects({
        productRootId: this.productRootId,
        page: this._redirectsPage,
        pageSize: this._redirectsPageSize,
      }),
    ]);

    if (!this.#isConnected || requestId !== this.#loadRequestId) return;
    this._isLoading = false;

    if (historyResult.error || redirectsResult.error) {
      this._errorMessage =
        historyResult.error?.message ||
        redirectsResult.error?.message ||
        localizeTerm(this, "merchelloSeo_failedToLoadSeo", "Failed to load SEO data");
      return;
    }

    this._history = historyResult.data ?? [];
    this._redirects = redirectsResult.data?.items ?? [];
    this._redirectsTotalItems = redirectsResult.data?.totalItems ?? this._redirects.length;
    this._redirectsTotalPages = redirectsResult.data?.totalPages ?? (this._redirects.length > 0 ? 1 : 0);
    this._emitPendingCount(this._history);
  }

  private async _loadRedirectsPage(page: number): Promise<void> {
    if (!this.productRootId) return;
    this._redirectsPage = page;
    const { data, error } = await MerchelloApi.queryUrlRedirects({
      productRootId: this.productRootId,
      page: this._redirectsPage,
      pageSize: this._redirectsPageSize,
    });
    if (!this.#isConnected) return;
    if (error || !data) {
      this._errorMessage = error?.message || localizeTerm(this, "merchelloSeo_failedToLoadSeo", "Failed to load SEO data");
      return;
    }
    this._redirects = data.items;
    this._redirectsTotalItems = data.totalItems;
    this._redirectsTotalPages = data.totalPages;
  }

  private _setBusy(id: string, busy: boolean): void {
    const next = new Set(this._busyIds);
    if (busy) {
      next.add(id);
    } else {
      next.delete(id);
    }
    this._busyIds = next;
  }

  private _localizeChangeKind(item: ProductUrlHistoryItemDto): string {
    const raw = item.changeKind;
    if (raw === 10 || String(raw).toLowerCase() === "localizedurl") {
      return localizeTerm(this, "merchelloSeo_changeKindLocalized", "Translated URL");
    }
    if (raw === 20 || String(raw).toLowerCase() === "varianturl") {
      return localizeTerm(this, "merchelloSeo_changeKindVariant", "Variant URL");
    }
    return localizeTerm(this, "merchelloSeo_changeKindRoot", "Product URL");
  }

  private _localizeResolution(item: ProductUrlHistoryItemDto): { label: string; cssClass: string } {
    if (isResolutionPending(item.resolution)) {
      return {
        label: localizeTerm(this, "merchelloSeo_resolutionPending", "Pending"),
        cssClass: item.resolutionCssClass || "badge-warning",
      };
    }
    if (isResolutionActive(item.resolution)) {
      const code = item.activeRedirectStatusCode ? ` (${item.activeRedirectStatusCode})` : "";
      return {
        label: `${localizeTerm(this, "merchelloSeo_resolutionRedirectActive", "Redirect Active")}${code}`,
        cssClass: item.resolutionCssClass || "badge-positive",
      };
    }
    return {
      label: localizeTerm(this, "merchelloSeo_resolutionDismissed", "Dismissed"),
      cssClass: item.resolutionCssClass || "badge-default",
    };
  }

  private async _activateRedirect(item: ProductUrlHistoryItemDto, statusCode: 301 | 302): Promise<void> {
    if (!this.canWrite || this._isAllStores || this._busyIds.has(item.id)) return;

    this._setBusy(item.id, true);
    const { data, error } = await MerchelloApi.activateRedirectFromHistory(item.id, { statusCode });
    if (!this.#isConnected) return;
    this._setBusy(item.id, false);

    if (error || !data) {
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(this, "merchelloStatus_error", "Error"),
          message:
            error?.message ??
            localizeTerm(this, "merchelloSeo_failedToActivateRedirect", "Failed to activate redirect."),
        },
      });
      return;
    }

    this.#notificationContext?.peek("positive", {
      data: {
        headline: localizeTerm(this, "merchelloSeo_redirectActivatedHeadline", "Redirect activated"),
        message: localizeTerm(
          this,
          "merchelloSeo_redirectActivatedMessage",
          "Created %0% redirect from %1% to %2%.",
          data.statusCode,
          data.sourcePath,
          data.targetPath,
        ),
      },
    });
    await this._loadData();
  }

  private async _dismissHistoryItem(item: ProductUrlHistoryItemDto): Promise<void> {
    if (!this.canWrite || this._isAllStores || this._busyIds.has(item.id)) return;

    this._setBusy(item.id, true);
    const { error } = await MerchelloApi.dismissProductUrlChange(item.id);
    if (!this.#isConnected) return;
    this._setBusy(item.id, false);

    if (error) {
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(this, "merchelloStatus_error", "Error"),
          message: error.message,
        },
      });
      return;
    }

    this.#notificationContext?.peek("positive", {
      data: {
        headline: localizeTerm(this, "merchelloSeo_dismissedHeadline", "Flag dismissed"),
        message: localizeTerm(
          this,
          "merchelloSeo_dismissedMessage",
          "URL change flag dismissed without creating a redirect.",
        ),
      },
    });
    await this._loadData();
  }

  private async _dismissAllPending(pendingCount: number): Promise<void> {
    if (!this.canWrite || this._isAllStores || this._isDismissingAll || !this.productRootId) return;

    const modalContext = this.#modalManager?.open(this, UMB_CONFIRM_MODAL, {
      data: {
        headline: localizeTerm(this, "merchelloSeo_dismissAllConfirmHeadline", "Dismiss Pending URL Changes"),
        content: localizeTerm(
          this,
          "merchelloSeo_dismissAllConfirmMessage",
          "Dismiss all %0% pending URL change flags for this product without creating any redirects?",
          pendingCount,
        ),
        confirmLabel: localizeTerm(this, "merchelloSeo_dismissAll", "Dismiss all"),
        color: "warning",
      },
    });

    try {
      await modalContext?.onSubmit();
    } catch {
      return;
    }
    if (!this.#isConnected) return;

    this._isDismissingAll = true;
    const { data, error } = await MerchelloApi.dismissAllProductUrlChanges(this.productRootId);
    if (!this.#isConnected) return;
    this._isDismissingAll = false;

    if (error) {
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(this, "merchelloStatus_error", "Error"),
          message: error.message,
        },
      });
      return;
    }

    this.#notificationContext?.peek("positive", {
      data: {
        headline: localizeTerm(this, "merchelloSeo_dismissedHeadline", "Flag dismissed"),
        message: localizeTerm(
          this,
          "merchelloSeo_dismissAllSuccess",
          "Dismissed %0% pending URL change flag(s).",
          data?.dismissedCount ?? pendingCount,
        ),
      },
    });
    await this._loadData();
  }

  private async _exportHistoryCsv(): Promise<void> {
    if (!this.productRootId || this._isExporting) return;

    this._isExporting = true;
    const { data, error } = await MerchelloApi.exportProductUrlHistoryCsv({
      productRootId: this.productRootId,
    });
    if (!this.#isConnected) return;
    this._isExporting = false;

    if (error || !data) {
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(this, "merchelloSeo_failedToExportCsv", "Failed to export CSV"),
          message: error?.message ?? "",
        },
      });
      return;
    }

    triggerBlobDownload(data.blob, data.filename);
  }

  private async _openRedirectModal(redirect?: UrlRedirectDto): Promise<void> {
    if (!this.#modalManager || !this.canWrite || this._isAllStores) return;

    const defaultTargetPath = this.currentRootUrl
      ? (this.currentRootUrl.startsWith("/") ? this.currentRootUrl : `/${this.currentRootUrl}`)
      : null;

    const modal = this.#modalManager.open(this, MERCHELLO_URL_REDIRECT_MODAL, {
      data: {
        redirect,
        defaultProductRootId: this.productRootId,
        defaultProductName: this.productName,
        defaultTargetPath,
      },
    });

    const result = await modal.onSubmit().catch(() => undefined);
    if (!this.#isConnected || !result?.redirect) return;

    this.#notificationContext?.peek("positive", {
      data: {
        headline: localizeTerm(this, "merchelloSeo_redirectSavedHeadline", "Redirect saved"),
        message: localizeTerm(
          this,
          "merchelloSeo_redirectSavedMessage",
          "Redirect from %0% to %1% saved.",
          result.redirect.sourcePath,
          result.redirect.targetPath,
        ),
      },
    });
    await this._loadData();
  }

  private async _deleteRedirect(
    redirectId: string,
    statusCode: number,
    sourcePath: string,
    targetPath: string,
  ): Promise<void> {
    if (!this.canWrite || this._isAllStores || this._busyIds.has(redirectId)) return;

    const modalContext = this.#modalManager?.open(this, UMB_CONFIRM_MODAL, {
      data: {
        headline: localizeTerm(this, "merchelloSeo_deleteRedirectHeadline", "Delete Redirect"),
        content: localizeTerm(
          this,
          "merchelloSeo_deleteRedirectConfirm",
          "Delete the %0% redirect from %1% to %2%? Old links will no longer be redirected.",
          statusCode,
          sourcePath,
          targetPath,
        ),
        confirmLabel: localizeTerm(this, "merchelloCommon_delete", "Delete"),
        color: "danger",
      },
    });

    try {
      await modalContext?.onSubmit();
    } catch {
      return;
    }
    if (!this.#isConnected) return;

    this._setBusy(redirectId, true);
    const { error } = await MerchelloApi.deleteUrlRedirect(redirectId);
    if (!this.#isConnected) return;
    this._setBusy(redirectId, false);

    if (error) {
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(this, "merchelloStatus_error", "Error"),
          message: error.message,
        },
      });
      return;
    }

    this.#notificationContext?.peek("positive", {
      data: {
        headline: localizeTerm(this, "merchelloSeo_redirectDeletedHeadline", "Redirect deleted"),
        message: localizeTerm(this, "merchelloSeo_redirectDeletedMessage", "Redirect removed."),
      },
    });
    await this._loadData();
  }

  override render() {
    if (!this.productRootId) return nothing;

    const pendingCount = this._history.filter((item) => isResolutionPending(item.resolution)).length;
    const canMutate = this.canWrite && !this._isAllStores;

    return html`
      <div class="seo-panel-stack">
        ${this._isAllStores
          ? html`
              <div class="info-banner" role="status">
                <uui-icon name="icon-info"></uui-icon>
                <span>
                  ${localizeTerm(
                    this,
                    "merchelloSeo_allStoresReadOnly",
                    "Select a specific store in the sidebar to create, activate, edit, dismiss, or delete redirects.",
                  )}
                </span>
              </div>
            `
          : nothing}

        ${pendingCount > 0
          ? html`
              <div class="warning-banner" role="status">
                <uui-icon name="icon-alert"></uui-icon>
                <div class="warning-body">
                  <strong>${localizeTerm(this, "merchelloSeo_pendingBannerTitle", "Product URL change flagged")}</strong>
                  <p>
                    ${localizeTerm(
                      this,
                      "merchelloSeo_pendingBannerBody",
                      "%0% URL change(s) have not been reviewed yet. No automatic redirect was created. Activate a 301/302 redirect below, export CSV for your CDN/server, or dismiss to clear the flag.",
                      pendingCount,
                    )}
                  </p>
                </div>
                ${canMutate
                  ? html`
                      <div class="warning-actions">
                        <uui-button
                          compact
                          look="secondary"
                          label=${localizeTerm(this, "merchelloSeo_dismissAll", "Dismiss all")}
                          ?disabled=${this._isDismissingAll}
                          @click=${() => void this._dismissAllPending(pendingCount)}>
                          ${localizeTerm(this, "merchelloSeo_dismissAll", "Dismiss all")}
                        </uui-button>
                      </div>
                    `
                  : nothing}
              </div>
            `
          : nothing}

        ${this._errorMessage
          ? html`
              <div class="error-banner" role="alert">
                <uui-icon name="icon-alert"></uui-icon>
                <span>${this._errorMessage}</span>
                <uui-button
                  compact
                  look="secondary"
                  label=${localizeTerm(this, "merchelloCommon_retry", "Retry")}
                  @click=${() => void this._loadData()}>
                  ${localizeTerm(this, "merchelloCommon_retry", "Retry")}
                </uui-button>
              </div>
            `
          : nothing}

        <uui-box headline=${localizeTerm(this, "merchelloSeo_urlHistoryHeading", "URL Change History")}>
          ${this._history.length > 0
            ? html`
                <uui-button
                  slot="header-actions"
                  compact
                  look="secondary"
                  label=${localizeTerm(this, "merchelloSeo_exportCsv", "Export CSV")}
                  ?disabled=${this._isExporting}
                  @click=${() => void this._exportHistoryCsv()}>
                  <uui-icon name="icon-download-alt"></uui-icon>
                  ${localizeTerm(this, "merchelloSeo_exportCsv", "Export CSV")}
                </uui-button>
              `
            : nothing}

          <p class="panel-description">
            ${localizeTerm(
              this,
              "merchelloSeo_urlHistoryDescription",
              "Recorded whenever this product's URL, translated slug, or variant URL changes. Merchello never creates automatic 301 redirects on save.",
            )}
          </p>

          ${this._isLoading
            ? html`<div class="loader-wrap"><uui-loader></uui-loader></div>`
            : this._history.length === 0
              ? html`
                  <merchello-empty-state
                    icon="icon-sitemap"
                    headline=${localizeTerm(this, "merchelloSeo_urlHistoryHeading", "URL Change History")}
                    message=${localizeTerm(this, "merchelloSeo_noHistoryEmpty", "No URL changes recorded yet.")}>
                  </merchello-empty-state>
                `
              : html`
                  <div class="table-container">
                    <uui-table>
                      <uui-table-head>
                        <uui-table-head-cell>${localizeTerm(this, "merchelloSeo_columnPreviousPath", "Previous URL")}</uui-table-head-cell>
                        <uui-table-head-cell>${localizeTerm(this, "merchelloSeo_columnNewPath", "New URL")}</uui-table-head-cell>
                        <uui-table-head-cell>${localizeTerm(this, "merchelloSeo_columnChangeType", "Type")}</uui-table-head-cell>
                        <uui-table-head-cell>${localizeTerm(this, "merchelloSeo_columnChanged", "Changed")}</uui-table-head-cell>
                        <uui-table-head-cell>${localizeTerm(this, "merchelloSeo_columnStatus", "Status")}</uui-table-head-cell>
                        ${canMutate
                          ? html`<uui-table-head-cell class="actions-col">${localizeTerm(this, "merchelloSeo_columnActions", "Actions")}</uui-table-head-cell>`
                          : nothing}
                      </uui-table-head>
                      ${this._history.map((item) => {
                        const res = this._localizeResolution(item);
                        const isPending = isResolutionPending(item.resolution);
                        const isActive = isResolutionActive(item.resolution);
                        const isBusy = this._busyIds.has(item.id) || (item.urlRedirectId ? this._busyIds.has(item.urlRedirectId) : false);

                        return html`
                          <uui-table-row>
                            <uui-table-cell class="path-cell"><code>${item.previousPath}</code></uui-table-cell>
                            <uui-table-cell class="path-cell"><code>${item.newPath}</code></uui-table-cell>
                            <uui-table-cell>
                              <div class="type-cell">
                                <span>${this._localizeChangeKind(item)}</span>
                                ${item.culture
                                  ? html`<span class="badge badge-default">${item.culture}</span>`
                                  : nothing}
                              </div>
                            </uui-table-cell>
                            <uui-table-cell>
                              <div class="changed-cell">
                                <span>${formatRelativeDate(item.dateChangedUtc)}</span>
                                ${item.changedBy
                                  ? html`<span class="actor-meta">${localizeTerm(this, "merchelloSeo_byActor", "by %0%", item.changedBy)}</span>`
                                  : nothing}
                              </div>
                            </uui-table-cell>
                            <uui-table-cell>
                              <span class="badge ${res.cssClass}">${res.label}</span>
                            </uui-table-cell>
                            ${canMutate
                              ? html`
                                  <uui-table-cell class="actions-col">
                                    <div class="row-actions">
                                      ${isActive && item.urlRedirectId
                                        ? html`
                                            <uui-button
                                              compact
                                              look="secondary"
                                              color="danger"
                                              label=${localizeTerm(this, "merchelloSeo_removeRedirect", "Remove redirect")}
                                              ?disabled=${isBusy}
                                              @click=${() =>
                                                void this._deleteRedirect(
                                                  item.urlRedirectId!,
                                                  item.activeRedirectStatusCode ?? 301,
                                                  item.previousPath,
                                                  item.activeRedirectTargetPath ?? item.newPath,
                                                )}>
                                              ${localizeTerm(this, "merchelloSeo_removeRedirect", "Remove redirect")}
                                            </uui-button>
                                          `
                                        : html`
                                            <uui-button
                                              compact
                                              look="primary"
                                              color="positive"
                                              label=${localizeTerm(this, "merchelloSeo_activate301", "Activate 301")}
                                              title=${localizeTerm(this, "merchelloSeo_activate301", "Activate 301")}
                                              ?disabled=${isBusy}
                                              @click=${() => void this._activateRedirect(item, 301)}>
                                              ${localizeTerm(this, "merchelloSeo_permanent301", "Permanent (301)")}
                                            </uui-button>
                                            <uui-button
                                              compact
                                              look="secondary"
                                              label=${localizeTerm(this, "merchelloSeo_activate302", "Activate 302")}
                                              title=${localizeTerm(this, "merchelloSeo_activate302", "Activate 302")}
                                              ?disabled=${isBusy}
                                              @click=${() => void this._activateRedirect(item, 302)}>
                                              ${localizeTerm(this, "merchelloSeo_temporary302", "Temporary (302)")}
                                            </uui-button>
                                            ${isPending
                                              ? html`
                                                  <uui-button
                                                    compact
                                                    look="default"
                                                    label=${localizeTerm(this, "merchelloSeo_dismiss", "Dismiss")}
                                                    ?disabled=${isBusy}
                                                    @click=${() => void this._dismissHistoryItem(item)}>
                                                    ${localizeTerm(this, "merchelloSeo_dismiss", "Dismiss")}
                                                  </uui-button>
                                                `
                                              : nothing}
                                          `}
                                    </div>
                                  </uui-table-cell>
                                `
                              : nothing}
                          </uui-table-row>
                        `;
                      })}
                    </uui-table>
                  </div>
                  ${this._redirectsTotalPages > 1
                    ? html`
                        <merchello-pagination
                          .state=${{
                            page: this._redirectsPage,
                            pageSize: this._redirectsPageSize,
                            totalItems: this._redirectsTotalItems,
                            totalPages: this._redirectsTotalPages,
                          } satisfies PaginationState}
                          @page-change=${(e: CustomEvent<PageChangeEventDetail>) => {
                            void this._loadRedirectsPage(e.detail.page);
                          }}>
                        </merchello-pagination>
                      `
                    : nothing}
                `}
        </uui-box>

        <uui-box headline=${localizeTerm(this, "merchelloSeo_activeRedirectsHeading", "Active Redirects")}>
          ${canMutate
            ? html`
                <uui-button
                  slot="header-actions"
                  compact
                  look="primary"
                  color="positive"
                  label=${localizeTerm(this, "merchelloSeo_addRedirect", "Add Redirect")}
                  @click=${() => void this._openRedirectModal()}>
                  <uui-icon name="icon-add"></uui-icon>
                  ${localizeTerm(this, "merchelloSeo_addRedirect", "Add Redirect")}
                </uui-button>
              `
            : nothing}

          <p class="panel-description">
            ${localizeTerm(
              this,
              "merchelloSeo_activeRedirectsProductDescription",
              "Explicit 301 and 302 redirects currently linked to this product.",
            )}
          </p>

          ${this._isLoading
            ? html`<div class="loader-wrap"><uui-loader></uui-loader></div>`
            : this._redirects.length === 0
              ? html`
                  <merchello-empty-state
                    icon="icon-directions-alt"
                    headline=${localizeTerm(this, "merchelloSeo_activeRedirectsHeading", "Active Redirects")}
                    message=${localizeTerm(this, "merchelloSeo_noRedirectsEmpty", "No active redirects configured.")}>
                    ${canMutate
                      ? html`
                          <uui-button
                            slot="actions"
                            look="primary"
                            color="positive"
                            label=${localizeTerm(this, "merchelloSeo_addRedirect", "Add Redirect")}
                            @click=${() => void this._openRedirectModal()}>
                            <uui-icon name="icon-add"></uui-icon>
                            ${localizeTerm(this, "merchelloSeo_addRedirect", "Add Redirect")}
                          </uui-button>
                        `
                      : nothing}
                  </merchello-empty-state>
                `
              : html`
                  <div class="table-container">
                    <uui-table>
                      <uui-table-head>
                        <uui-table-head-cell>${localizeTerm(this, "merchelloSeo_columnSourcePath", "From Path")}</uui-table-head-cell>
                        <uui-table-head-cell>${localizeTerm(this, "merchelloSeo_columnTargetPath", "To Path")}</uui-table-head-cell>
                        <uui-table-head-cell>${localizeTerm(this, "merchelloSeo_columnCode", "Code")}</uui-table-head-cell>
                        <uui-table-head-cell>${localizeTerm(this, "merchelloSeo_columnLanguage", "Language")}</uui-table-head-cell>
                        <uui-table-head-cell>${localizeTerm(this, "merchelloSeo_columnOrigin", "Source")}</uui-table-head-cell>
                        <uui-table-head-cell>${localizeTerm(this, "merchelloSeo_columnUpdated", "Updated")}</uui-table-head-cell>
                        ${canMutate
                          ? html`<uui-table-head-cell class="actions-col">${localizeTerm(this, "merchelloSeo_columnActions", "Actions")}</uui-table-head-cell>`
                          : nothing}
                      </uui-table-head>
                      ${this._redirects.map((r) => {
                        const isBusy = this._busyIds.has(r.id);
                        return html`
                          <uui-table-row>
                            <uui-table-cell class="path-cell"><code>${r.sourcePath}</code></uui-table-cell>
                            <uui-table-cell class="path-cell"><code>${r.targetPath}</code></uui-table-cell>
                            <uui-table-cell>
                              <span class="badge ${r.statusCode === 301 ? "badge-positive" : "badge-default"}">
                                ${r.statusCode}
                              </span>
                            </uui-table-cell>
                            <uui-table-cell>
                              ${r.culture || localizeTerm(this, "merchelloSeo_allLanguages", "All languages")}
                            </uui-table-cell>
                            <uui-table-cell>
                              <span class="badge badge-default">
                                ${r.isFromHistory
                                  ? localizeTerm(this, "merchelloSeo_originHistory", "History")
                                  : localizeTerm(this, "merchelloSeo_originManual", "Manual")}
                              </span>
                            </uui-table-cell>
                            <uui-table-cell>${formatRelativeDate(r.dateUpdatedUtc)}</uui-table-cell>
                            ${canMutate
                              ? html`
                                  <uui-table-cell class="actions-col">
                                    <div class="row-actions">
                                      <uui-button
                                        compact
                                        look="secondary"
                                        label=${localizeTerm(this, "merchelloCommon_edit", "Edit")}
                                        ?disabled=${isBusy}
                                        @click=${() => void this._openRedirectModal(r)}>
                                        ${localizeTerm(this, "merchelloCommon_edit", "Edit")}
                                      </uui-button>
                                      <uui-button
                                        compact
                                        look="secondary"
                                        color="danger"
                                        label=${localizeTerm(this, "merchelloCommon_delete", "Delete")}
                                        ?disabled=${isBusy}
                                        @click=${() =>
                                          void this._deleteRedirect(r.id, r.statusCode, r.sourcePath, r.targetPath)}>
                                        ${localizeTerm(this, "merchelloCommon_delete", "Delete")}
                                      </uui-button>
                                    </div>
                                  </uui-table-cell>
                                `
                              : nothing}
                          </uui-table-row>
                        `;
                      })}
                    </uui-table>
                  </div>
                  ${this._redirectsTotalPages > 1
                    ? html`
                        <merchello-pagination
                          .state=${{
                            page: this._redirectsPage,
                            pageSize: this._redirectsPageSize,
                            totalItems: this._redirectsTotalItems,
                            totalPages: this._redirectsTotalPages,
                          } satisfies PaginationState}
                          @page-change=${(e: CustomEvent<PageChangeEventDetail>) => {
                            void this._loadRedirectsPage(e.detail.page);
                          }}>
                        </merchello-pagination>
                      `
                    : nothing}
                `}
        </uui-box>
      </div>
    `;
  }

  static override readonly styles = [
    merchelloTableStyles,
    badgeStyles,
    css`
      :host {
        display: block;
      }

      .seo-panel-stack {
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-5);
      }

      .panel-description {
        margin: 0 0 var(--uui-size-space-4);
        font-size: var(--uui-type-small-size);
        color: var(--uui-color-text-alt);
      }

      .warning-banner {
        display: flex;
        align-items: flex-start;
        flex-wrap: wrap;
        gap: var(--uui-size-space-3);
        padding: var(--uui-size-space-4);
        border: 1px solid var(--merchello-color-warning-status-background, #8a6500);
        border-inline-start: 4px solid var(--merchello-color-warning-status-background, #8a6500);
        border-radius: var(--uui-border-radius);
        background: color-mix(in srgb, var(--uui-color-warning) 14%, var(--uui-color-surface));
      }

      .warning-banner uui-icon {
        color: var(--merchello-color-warning-status-background, #8a6500);
        font-size: 20px;
        flex-shrink: 0;
        margin-top: 2px;
      }

      .warning-body {
        flex: 1 1 280px;
      }

      .warning-body strong {
        display: block;
        margin-bottom: var(--uui-size-space-1);
      }

      .warning-body p {
        margin: 0;
        font-size: var(--uui-type-small-size);
        color: var(--uui-color-text);
      }

      .warning-actions {
        display: flex;
        gap: var(--uui-size-space-2);
        align-items: center;
        flex-wrap: wrap;
      }

      .info-banner,
      .error-banner {
        display: flex;
        align-items: center;
        gap: var(--uui-size-space-3);
        padding: var(--uui-size-space-3) var(--uui-size-space-4);
        border-radius: var(--uui-border-radius);
        font-size: var(--uui-type-small-size);
      }

      .info-banner {
        background: var(--uui-color-surface);
        border: 1px solid var(--uui-color-border);
        border-inline-start: 4px solid var(--uui-color-selected);
      }

      .error-banner {
        background: color-mix(in srgb, var(--uui-color-danger) 10%, var(--uui-color-surface));
        border-inline-start: 4px solid var(--uui-color-danger);
        color: var(--uui-color-danger);
      }

      .loader-wrap {
        display: flex;
        justify-content: center;
        padding: var(--uui-size-space-5);
      }

      .path-cell code {
        font-family: var(--uui-font-monospace, monospace);
        font-size: var(--uui-type-small-size);
        word-break: break-all;
      }

      .type-cell {
        display: flex;
        align-items: center;
        flex-wrap: wrap;
        gap: var(--uui-size-space-2);
      }

      .changed-cell {
        display: flex;
        flex-direction: column;
        gap: 2px;
      }

      .actor-meta {
        font-size: 0.75rem;
        color: var(--uui-color-text-alt);
      }

      .actions-col {
        text-align: end;
      }

      .row-actions {
        display: flex;
        justify-content: flex-end;
        flex-wrap: nowrap;
        gap: var(--uui-size-space-2);
      }
    `,
  ];
}

declare global {
  interface HTMLElementTagNameMap {
    "merchello-product-url-history-panel": MerchelloProductUrlHistoryPanelElement;
  }
}
