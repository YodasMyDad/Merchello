import { LitElement, html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { UMB_MODAL_MANAGER_CONTEXT, UMB_CONFIRM_MODAL } from "@umbraco-cms/backoffice/modal";
import type { UmbModalManagerContext } from "@umbraco-cms/backoffice/modal";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import { MerchelloApi } from "@api/merchello-api.js";
import type {
  ProductSitemapSummaryDto,
  ProductUrlChangeResolution,
  ProductUrlHistoryItemDto,
  UrlRedirectCsvImportResultDto,
  UrlRedirectDto,
  UrlRedirectListItemDto,
} from "@products/types/product-seo.types.js";
import { MERCHELLO_URL_REDIRECT_MODAL } from "@products/modals/url-redirect-modal.token.js";
import { MERCHELLO_URL_REDIRECT_CSV_IMPORT_MODAL } from "@products/modals/url-redirect-csv-import-modal.token.js";
import type { PaginationState, PageChangeEventDetail } from "@shared/types/pagination.types.js";
import { badgeStyles } from "@shared/styles/badge.styles.js";
import { collectionLayoutStyles } from "@shared/styles/collection-layout.styles.js";
import { merchelloTableStyles } from "@shared/styles/table.styles.js";
import { formatNumber, formatRelativeDate, getSafeHttpOrRelativeUrl } from "@shared/utils/formatting.js";
import { triggerBlobDownload } from "@shared/utils/file-download.js";
import { getProductSeoTabHref } from "@shared/utils/navigation.js";
import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import { MerchelloPermissionsController } from "@permissions/controllers/permissions.controller.js";
import {
  ALL_STORES_TOKEN,
  getActiveStoreId,
  MERCHELLO_STORE_CHANGED_EVENT,
} from "@stores/services/active-store.store.js";
import { localizeTerm } from "@localization/utils/localize.js";
import "@shared/components/pagination.element.js";
import "@shared/components/merchello-empty-state.element.js";

type SeoSubTab = "history" | "redirects";
type ResolutionFilterValue = "pending" | "all" | "active" | "dismissed";

function isResolutionPending(value: ProductUrlHistoryItemDto["resolution"]): boolean {
  return value === 0 || String(value).toLowerCase() === "pending";
}

function isResolutionActive(value: ProductUrlHistoryItemDto["resolution"]): boolean {
  return value === 10 || String(value).toLowerCase() === "redirectactive";
}

/**
 * Products workspace view (`Merchello.Products.SeoView`) for managing:
 * - Virtual Product XML Sitemap summary & live URL
 * - Store-wide Pending Product URL Change flags & history (explicit activate / dismiss / CSV export)
 * - Active 301 / 302 redirects CRUD & CSV import/export
 */
@customElement("merchello-product-seo-view")
export class MerchelloProductSeoViewElement extends UmbElementMixin(LitElement) {
  @state() private _activeTab: SeoSubTab = "history";
  @state() private _isAllStores = false;

  // Sitemap summary state
  @state() private _sitemapSummary: ProductSitemapSummaryDto | null = null;
  @state() private _isLoadingSitemap = true;
  @state() private _sitemapError: string | null = null;

  // History state
  @state() private _historyItems: ProductUrlHistoryItemDto[] = [];
  @state() private _historyResolutionFilter: ResolutionFilterValue = "pending";
  @state() private _historySearch = "";
  @state() private _historyPage = 1;
  @state() private _historyTotalItems = 0;
  @state() private _historyTotalPages = 0;
  @state() private _pendingTotalCount = 0;
  @state() private _isLoadingHistory = true;
  @state() private _historyError: string | null = null;

  // Redirects state
  @state() private _redirects: UrlRedirectListItemDto[] = [];
  @state() private _redirectSearch = "";
  @state() private _redirectStatusFilter = "all";
  @state() private _redirectOriginFilter = "all";
  @state() private _redirectPage = 1;
  @state() private _redirectTotalItems = 0;
  @state() private _redirectTotalPages = 0;
  @state() private _unfilteredRedirectTotalCount = 0;
  @state() private _isLoadingRedirects = false;
  @state() private _redirectsError: string | null = null;

  // Mutation / CSV state
  @state() private _busyIds = new Set<string>();
  @state() private _isExporting = false;
  @state() private _importResult: UrlRedirectCsvImportResultDto | null = null;
  @state() private _showAllImportErrors = false;

  #permissions = new MerchelloPermissionsController(this);
  #modalManager?: UmbModalManagerContext;
  #notificationContext?: UmbNotificationContext;
  #isConnected = false;
  #historyRequestId = 0;
  #redirectsRequestId = 0;
  #searchTimer: ReturnType<typeof setTimeout> | null = null;

  private readonly _pageSize = 25;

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
    this._historyPage = 1;
    this._redirectPage = 1;
    this._importResult = null;
    void this._loadAll();
  };

  override connectedCallback(): void {
    super.connectedCallback();
    this.#isConnected = true;
    this._syncStoreScope();
    window.addEventListener(MERCHELLO_STORE_CHANGED_EVENT, this.#handleStoreChanged);
    void this._loadAll();
  }

  override disconnectedCallback(): void {
    this.#isConnected = false;
    window.removeEventListener(MERCHELLO_STORE_CHANGED_EVENT, this.#handleStoreChanged);
    if (this.#searchTimer) {
      clearTimeout(this.#searchTimer);
      this.#searchTimer = null;
    }
    super.disconnectedCallback();
  }

  private _syncStoreScope(): void {
    this._isAllStores = (getActiveStoreId() ?? "").toLowerCase() === ALL_STORES_TOKEN;
  }

  private async _loadAll(): Promise<void> {
    await Promise.all([
      this._loadSitemapSummary(),
      this._loadHistory(),
      this._loadRedirects(),
    ]);
  }

  private async _loadSitemapSummary(): Promise<void> {
    this._isLoadingSitemap = true;
    this._sitemapError = null;
    const { data, error } = await MerchelloApi.getProductSitemapSummary();
    if (!this.#isConnected) return;
    this._isLoadingSitemap = false;
    if (error) {
      this._sitemapSummary = null;
      this._sitemapError =
        error.message ||
        localizeTerm(this, "merchelloSeo_failedToLoadSitemap", "Failed to load sitemap summary.");
      return;
    }
    this._sitemapSummary = data ?? null;
  }

  private _resolveResolutionQueryValue(): ProductUrlChangeResolution | "" {
    switch (this._historyResolutionFilter) {
      case "pending":
        return 0;
      case "active":
        return 10;
      case "dismissed":
        return 20;
      default:
        return "";
    }
  }

  private async _loadHistory(): Promise<void> {
    const requestId = ++this.#historyRequestId;
    this._isLoadingHistory = true;
    this._historyError = null;

    const resolution = this._resolveResolutionQueryValue();
    const { data, error } = await MerchelloApi.queryProductUrlHistory({
      resolution,
      search: this._historySearch.trim() || undefined,
      page: this._historyPage,
      pageSize: this._pageSize,
    });

    if (!this.#isConnected || requestId !== this.#historyRequestId) return;
    this._isLoadingHistory = false;

    if (error || !data) {
      this._historyError = error?.message || localizeTerm(this, "merchelloSeo_failedToLoadSeo", "Failed to load SEO data");
      return;
    }

    this._historyItems = data.items;
    this._historyTotalItems = data.totalItems;
    this._historyTotalPages = data.totalPages;
    if (this._historyResolutionFilter === "pending" && !this._historySearch.trim()) {
      this._pendingTotalCount = data.totalItems;
    } else {
      void this._refreshPendingCount();
    }
  }

  private async _refreshPendingCount(): Promise<void> {
    const { data } = await MerchelloApi.queryProductUrlHistory({
      resolution: 0,
      page: 1,
      pageSize: 1,
    });
    if (!this.#isConnected || !data) return;
    this._pendingTotalCount = data.totalItems;
  }

  private async _loadRedirects(): Promise<void> {
    const requestId = ++this.#redirectsRequestId;
    this._isLoadingRedirects = true;
    this._redirectsError = null;

    const statusCode =
      this._redirectStatusFilter === "301"
        ? 301
        : this._redirectStatusFilter === "302"
          ? 302
          : undefined;
    const isFromHistory =
      this._redirectOriginFilter === "history"
        ? true
        : this._redirectOriginFilter === "manual"
          ? false
          : undefined;

    const { data, error } = await MerchelloApi.queryUrlRedirects({
      search: this._redirectSearch.trim() || undefined,
      statusCode,
      isFromHistory,
      page: this._redirectPage,
      pageSize: this._pageSize,
    });

    if (!this.#isConnected || requestId !== this.#redirectsRequestId) return;
    this._isLoadingRedirects = false;

    if (error || !data) {
      this._redirectsError = error?.message || localizeTerm(this, "merchelloSeo_failedToLoadSeo", "Failed to load SEO data");
      return;
    }

    this._redirects = data.items;
    this._redirectTotalItems = data.totalItems;
    this._redirectTotalPages = data.totalPages;
    const isUnfiltered =
      !this._redirectSearch.trim() &&
      this._redirectStatusFilter === "all" &&
      this._redirectOriginFilter === "all";
    if (isUnfiltered) {
      this._unfilteredRedirectTotalCount = data.totalItems;
    } else {
      void this._refreshUnfilteredRedirectCount();
    }
  }

  private async _refreshUnfilteredRedirectCount(): Promise<void> {
    const { data } = await MerchelloApi.queryUrlRedirects({
      page: 1,
      pageSize: 1,
    });
    if (!this.#isConnected || !data) return;
    this._unfilteredRedirectTotalCount = data.totalItems;
  }

  private _scheduleSearch(target: SeoSubTab): void {
    if (this.#searchTimer) {
      clearTimeout(this.#searchTimer);
    }
    this.#searchTimer = setTimeout(() => {
      this.#searchTimer = null;
      if (target === "history") {
        this._historyPage = 1;
        void this._loadHistory();
      } else {
        this._redirectPage = 1;
        void this._loadRedirects();
      }
    }, 250);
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

  private async _copySitemapUrl(): Promise<void> {
    const url = this._sitemapSummary?.sitemapUrl;
    if (!url) return;
    if (typeof navigator === "undefined" || !navigator.clipboard) {
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(this, "merchelloStatus_error", "Error"),
          message: localizeTerm(
            this,
            "merchelloSeo_sitemapCopyFailed",
            "Unable to copy sitemap URL. Copy it manually from the box below.",
          ),
        },
      });
      return;
    }
    try {
      await navigator.clipboard.writeText(url);
      this.#notificationContext?.peek("positive", {
        data: {
          headline: localizeTerm(this, "merchelloSeo_sitemapCopyUrl", "Copy URL"),
          message: localizeTerm(this, "merchelloSeo_sitemapUrlCopied", "Sitemap URL copied to clipboard."),
        },
      });
    } catch {
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(this, "merchelloStatus_error", "Error"),
          message: localizeTerm(
            this,
            "merchelloSeo_sitemapCopyFailed",
            "Unable to copy sitemap URL. Copy it manually from the box below.",
          ),
        },
      });
    }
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
    if (!this._canMutate() || this._busyIds.has(item.id)) return;

    this._setBusy(item.id, true);
    const { data, error } = await MerchelloApi.activateRedirectFromHistory(item.id, { statusCode });
    if (!this.#isConnected) return;
    this._setBusy(item.id, false);

    if (error || !data) {
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(this, "merchelloStatus_error", "Error"),
          message: error?.message ?? "",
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
    await Promise.all([this._loadHistory(), this._loadRedirects()]);
  }

  private async _dismissHistoryItem(item: ProductUrlHistoryItemDto): Promise<void> {
    if (!this._canMutate() || this._busyIds.has(item.id)) return;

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
    await this._loadHistory();
  }

  private async _openRedirectModal(redirect?: UrlRedirectDto): Promise<void> {
    if (!this.#modalManager || !this._canMutate()) return;

    const modal = this.#modalManager.open(this, MERCHELLO_URL_REDIRECT_MODAL, {
      data: { redirect },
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
    await Promise.all([this._loadRedirects(), this._loadHistory()]);
  }

  private async _deleteRedirect(
    id: string,
    statusCode: number,
    sourcePath: string,
    targetPath: string,
  ): Promise<void> {
    if (!this._canMutate() || this._busyIds.has(id)) return;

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

    this._setBusy(id, true);
    const { error } = await MerchelloApi.deleteUrlRedirect(id);
    if (!this.#isConnected) return;
    this._setBusy(id, false);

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
    await Promise.all([this._loadRedirects(), this._loadHistory()]);
  }

  private async _exportHistoryCsv(): Promise<void> {
    if (this._isExporting) return;
    this._isExporting = true;
    const { data, error } = await MerchelloApi.exportProductUrlHistoryCsv({
      resolution: this._resolveResolutionQueryValue(),
      search: this._historySearch.trim() || undefined,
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

  private async _exportRedirectsCsv(): Promise<void> {
    if (this._isExporting) return;
    this._isExporting = true;
    const { data, error } = await MerchelloApi.exportUrlRedirectsCsv({
      search: this._redirectSearch.trim() || undefined,
      statusCode:
        this._redirectStatusFilter === "301"
          ? 301
          : this._redirectStatusFilter === "302"
            ? 302
            : undefined,
      isFromHistory:
        this._redirectOriginFilter === "history"
          ? true
          : this._redirectOriginFilter === "manual"
            ? false
            : undefined,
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

  private async _openCsvImportModal(): Promise<void> {
    if (!this.#modalManager || !this._canMutate()) return;

    const modal = this.#modalManager.open(this, MERCHELLO_URL_REDIRECT_CSV_IMPORT_MODAL, {
      data: { overwriteExistingDefault: false },
    });

    const value = await modal.onSubmit().catch(() => undefined);
    if (!this.#isConnected || !value?.result) return;

    const data = value.result;
    this._importResult = data;
    this._showAllImportErrors = false;
    this.#notificationContext?.peek(data.errorCount > 0 || data.notProcessedCount > 0 ? "warning" : "positive", {
      data: {
        headline: this._csvImportHeadline(data),
        message: localizeTerm(
          this,
          "merchelloSeo_csvImportSummary",
          "Created: %0% · Updated: %1% · Skipped: %2% · Errors: %3%",
          data.createdCount,
          data.updatedCount,
          data.skippedCount,
          data.errorCount,
        ),
      },
    });
    this._redirectPage = 1;
    await this._loadRedirects();
  }

  private _csvImportHeadline(result: UrlRedirectCsvImportResultDto): string {
    return result.notProcessedCount > 0
      ? localizeTerm(this, "merchelloSeo_csvImportStoppedHeadline", "CSV import stopped")
      : localizeTerm(this, "merchelloSeo_csvImportResultHeadline", "CSV import finished");
  }

  private _clearHistoryFilters(): void {
    this._historySearch = "";
    this._historyResolutionFilter = "all";
    this._historyPage = 1;
    void this._loadHistory();
  }

  private _clearRedirectFilters(): void {
    this._redirectSearch = "";
    this._redirectStatusFilter = "all";
    this._redirectOriginFilter = "all";
    this._redirectPage = 1;
    void this._loadRedirects();
  }

  private _canMutate(): boolean {
    return this.#permissions.has(MERCHELLO_PERMISSIONS.catalogWrite) && !this._isAllStores;
  }

  private _renderSitemapCard(): unknown {
    const summary = this._sitemapSummary;
    const safeUrl = getSafeHttpOrRelativeUrl(summary?.sitemapUrl);
    const totalExcluded = summary
      ? summary.excludedDraftOrArchivedCount +
        summary.excludedNoIndexCount +
        summary.excludedScheduledCount +
        summary.excludedMissingUrlCount
      : 0;

    return html`
      <uui-box headline=${localizeTerm(this, "merchelloSeo_sitemapHeading", "Virtual Product XML Sitemap")}>
        ${summary
          ? html`
              <div slot="header-actions" class="sitemap-header-actions">
                <uui-button
                  compact
                  look="secondary"
                  label=${localizeTerm(this, "merchelloSeo_sitemapCopyUrl", "Copy URL")}
                  @click=${() => void this._copySitemapUrl()}>
                  <uui-icon name="icon-documents"></uui-icon>
                  ${localizeTerm(this, "merchelloSeo_sitemapCopyUrl", "Copy URL")}
                </uui-button>
                ${safeUrl
                  ? html`
                      <uui-button
                        compact
                        look="secondary"
                        label=${localizeTerm(this, "merchelloSeo_sitemapOpenXml", "Open XML")}
                        href=${safeUrl}
                        target="_blank"
                        rel="noopener noreferrer"
                        data-router-slot="disabled">
                        ${localizeTerm(this, "merchelloSeo_sitemapOpenXml", "Open XML")}
                        <uui-icon name="icon-out"></uui-icon>
                      </uui-button>
                    `
                  : nothing}
              </div>
            `
          : nothing}

        <p class="card-description">
          ${localizeTerm(
            this,
            "merchelloSeo_sitemapDescription",
            "Dynamically generated XML sitemap for search engines. Automatically excludes Draft, Archived, scheduled-unpublished, and NoIndex products.",
          )}
        </p>

        ${this._isLoadingSitemap
          ? html`<uui-loader></uui-loader>`
          : this._sitemapError
            ? html`
                <div class="error-banner" role="alert">
                  <uui-icon name="icon-alert"></uui-icon>
                  <span class="error-banner-text">${this._sitemapError}</span>
                  <uui-button
                    compact
                    look="secondary"
                    label=${localizeTerm(this, "merchelloCommon_retry", "Retry")}
                    @click=${() => void this._loadSitemapSummary()}>
                    ${localizeTerm(this, "merchelloCommon_retry", "Retry")}
                  </uui-button>
                </div>
              `
            : summary
            ? html`
                <div class="sitemap-url-bar">
                  <code>${summary.sitemapUrl}</code>
                  ${summary.isIndexPaginated
                    ? html`
                        <span class="badge badge-default">
                          ${localizeTerm(
                            this,
                            "merchelloSeo_sitemapPaginatedBadge",
                            "Index (%0% pages)",
                            summary.pageCount,
                          )}
                        </span>
                      `
                    : nothing}
                </div>

                <div class="sitemap-metrics">
                  <div class="metric-card">
                    <span class="metric-label">
                      ${localizeTerm(this, "merchelloSeo_sitemapIndexedProducts", "Indexed products")}
                    </span>
                    <strong class="metric-value">${formatNumber(summary.indexedProductCount)}</strong>
                  </div>
                  <div class="metric-card">
                    <span class="metric-label">
                      ${localizeTerm(this, "merchelloSeo_sitemapTotalUrls", "Sitemap URLs")}
                    </span>
                    <strong class="metric-value">${formatNumber(summary.totalUrlCount)}</strong>
                  </div>
                  <div class="metric-card">
                    <span class="metric-label">
                      ${localizeTerm(this, "merchelloSeo_sitemapExcluded", "Excluded")}
                    </span>
                    <strong class="metric-value">${formatNumber(totalExcluded)}</strong>
                  </div>
                  <div class="metric-card">
                    <span class="metric-label">
                      ${localizeTerm(this, "merchelloSeo_sitemapLastModified", "Last modified")}
                    </span>
                    <strong class="metric-value metric-date">
                      ${summary.lastModifiedUtc ? formatRelativeDate(summary.lastModifiedUtc) : "—"}
                    </strong>
                  </div>
                </div>

                ${totalExcluded > 0
                  ? html`
                      <p class="excluded-breakdown">
                        ${localizeTerm(
                          this,
                          "merchelloSeo_sitemapExcludedBreakdown",
                          "Draft/Archived: %0% · NoIndex: %1% · Scheduled: %2% · Missing URL: %3%",
                          summary.excludedDraftOrArchivedCount,
                          summary.excludedNoIndexCount,
                          summary.excludedScheduledCount,
                          summary.excludedMissingUrlCount,
                        )}
                      </p>
                    `
                  : nothing}
              `
            : nothing}
      </uui-box>
    `;
  }

  private _renderHistoryTab(): unknown {
    const canMutate = this._canMutate();
    const paginationState: PaginationState = {
      page: this._historyPage,
      pageSize: this._pageSize,
      totalItems: this._historyTotalItems,
      totalPages: this._historyTotalPages,
    };

    const resolutionOptions = [
      {
        name: localizeTerm(this, "merchelloSeo_resolutionPending", "Pending"),
        value: "pending",
        selected: this._historyResolutionFilter === "pending",
      },
      {
        name: localizeTerm(this, "merchelloSeo_filterAllStatuses", "All statuses"),
        value: "all",
        selected: this._historyResolutionFilter === "all",
      },
      {
        name: localizeTerm(this, "merchelloSeo_resolutionRedirectActive", "Redirect Active"),
        value: "active",
        selected: this._historyResolutionFilter === "active",
      },
      {
        name: localizeTerm(this, "merchelloSeo_resolutionDismissed", "Dismissed"),
        value: "dismissed",
        selected: this._historyResolutionFilter === "dismissed",
      },
    ];

    return html`
      <div class="info-banner" role="note">
        <uui-icon name="icon-info"></uui-icon>
        <span>
          ${localizeTerm(
            this,
            "merchelloSeo_historyWorkflowBanner",
            "When a product URL changes, Merchello queues it here for your review rather than creating automatic redirects. Choose Permanent (301) or Temporary (302) to activate a redirect, export CSV for your CDN/server, or dismiss to clear the flag.",
          )}
        </span>
      </div>

      <div class="filters">
        <div class="filters-top">
          <div class="search-box">
            <uui-input
              type="search"
              label=${localizeTerm(this, "merchelloSeo_searchHistoryPlaceholder", "Search by path or product name...")}
              placeholder=${localizeTerm(this, "merchelloSeo_searchHistoryPlaceholder", "Search by path or product name...")}
              .value=${this._historySearch}
              @input=${(e: Event) => {
                this._historySearch = (e.target as HTMLInputElement).value;
                this._scheduleSearch("history");
              }}>
              <uui-icon name="icon-search" slot="prepend"></uui-icon>
              ${this._historySearch
                ? html`
                    <uui-button
                      slot="append"
                      compact
                      look="default"
                      label=${localizeTerm(this, "merchelloCommon_clear", "Clear")}
                      @click=${() => {
                        this._historySearch = "";
                        this._historyPage = 1;
                        void this._loadHistory();
                      }}>
                      <uui-icon name="icon-wrong"></uui-icon>
                    </uui-button>
                  `
                : nothing}
            </uui-input>
          </div>
          <uui-select
            label=${localizeTerm(this, "merchelloSeo_columnStatus", "Status")}
            .options=${resolutionOptions}
            @change=${(e: Event) => {
              this._historyResolutionFilter = (e.target as HTMLSelectElement).value as ResolutionFilterValue;
              this._historyPage = 1;
              void this._loadHistory();
            }}>
          </uui-select>
          <div class="header-actions">
            <uui-button
              look="secondary"
              label=${localizeTerm(this, "merchelloSeo_exportCsv", "Export CSV")}
              ?disabled=${this._isExporting}
              @click=${() => void this._exportHistoryCsv()}>
              <uui-icon name="icon-download-alt"></uui-icon>
              ${localizeTerm(this, "merchelloSeo_exportCsv", "Export CSV")}
            </uui-button>
          </div>
        </div>
      </div>

      ${this._historyError
        ? html`<div class="error-banner" role="alert">${this._historyError}</div>`
        : nothing}

      ${this._isLoadingHistory
        ? html`<div class="loader-wrap"><uui-loader></uui-loader></div>`
        : this._historyItems.length === 0
          ? html`
              <merchello-empty-state
                icon="icon-sitemap"
                headline=${localizeTerm(this, "merchelloSeo_urlHistoryHeading", "URL Change History")}
                message=${localizeTerm(
                  this,
                  "merchelloSeo_noHistoryFilteredEmpty",
                  "No URL changes match the current filter.",
                )}>
                ${this._historySearch.trim() || this._historyResolutionFilter !== "all"
                  ? html`
                      <uui-button
                        slot="actions"
                        look="secondary"
                        label=${localizeTerm(this, "merchelloCommon_clearFilters", "Clear filters")}
                        @click=${this._clearHistoryFilters}>
                        ${localizeTerm(this, "merchelloCommon_clearFilters", "Clear filters")}
                      </uui-button>
                    `
                  : nothing}
              </merchello-empty-state>
            `
          : html`
              <div class="table-container">
                <uui-table>
                  <uui-table-head>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloProducts_columnProduct", "Product")}</uui-table-head-cell>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloSeo_columnPreviousPath", "Previous URL")}</uui-table-head-cell>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloSeo_columnNewPath", "New URL")}</uui-table-head-cell>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloSeo_columnChangeType", "Type")}</uui-table-head-cell>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloSeo_columnChanged", "Changed")}</uui-table-head-cell>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloSeo_columnStatus", "Status")}</uui-table-head-cell>
                    ${canMutate
                      ? html`<uui-table-head-cell class="actions-col">${localizeTerm(this, "merchelloSeo_columnActions", "Actions")}</uui-table-head-cell>`
                      : nothing}
                  </uui-table-head>
                  ${this._historyItems.map((item) => {
                    const res = this._localizeResolution(item);
                    const isPending = isResolutionPending(item.resolution);
                    const isActive = isResolutionActive(item.resolution);
                    const isBusy =
                      this._busyIds.has(item.id) ||
                      (item.urlRedirectId ? this._busyIds.has(item.urlRedirectId) : false);

                    return html`
                      <uui-table-row>
                        <uui-table-cell>
                          <a class="product-link" href=${getProductSeoTabHref(item.productRootId)}>
                            ${item.productName || localizeTerm(this, "merchelloProducts_columnProduct", "Product")}
                          </a>
                        </uui-table-cell>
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

              <merchello-pagination
                .state=${paginationState}
                @page-change=${(e: CustomEvent<PageChangeEventDetail>) => {
                  this._historyPage = e.detail.page;
                  void this._loadHistory();
                }}>
              </merchello-pagination>
            `}
    `;
  }

  private _renderRedirectsTab(): unknown {
    const canMutate = this._canMutate();
    const paginationState: PaginationState = {
      page: this._redirectPage,
      pageSize: this._pageSize,
      totalItems: this._redirectTotalItems,
      totalPages: this._redirectTotalPages,
    };

    const statusOptions = [
      {
        name: localizeTerm(this, "merchelloSeo_filterAllCodes", "All redirect types"),
        value: "all",
        selected: this._redirectStatusFilter === "all",
      },
      {
        name: localizeTerm(this, "merchelloSeo_permanent301", "Permanent (301)"),
        value: "301",
        selected: this._redirectStatusFilter === "301",
      },
      {
        name: localizeTerm(this, "merchelloSeo_temporary302", "Temporary (302)"),
        value: "302",
        selected: this._redirectStatusFilter === "302",
      },
    ];

    const originOptions = [
      {
        name: localizeTerm(this, "merchelloSeo_filterAllSources", "All sources"),
        value: "all",
        selected: this._redirectOriginFilter === "all",
      },
      {
        name: localizeTerm(this, "merchelloSeo_originHistory", "History"),
        value: "history",
        selected: this._redirectOriginFilter === "history",
      },
      {
        name: localizeTerm(this, "merchelloSeo_originManual", "Manual"),
        value: "manual",
        selected: this._redirectOriginFilter === "manual",
      },
    ];

    return html`
      <div class="info-banner" role="note">
        <uui-icon name="icon-info"></uui-icon>
        <span>
          ${localizeTerm(
            this,
            "merchelloSeo_historyWorkflowBanner",
            "When a product URL changes, Merchello queues it here for your review rather than creating automatic redirects. Choose Permanent (301) or Temporary (302) to activate a redirect, export CSV for your CDN/server, or dismiss to clear the flag.",
          )}
        </span>
      </div>

      <div class="filters">
        <div class="filters-top">
          <div class="search-box">
            <uui-input
              type="search"
              label=${localizeTerm(this, "merchelloSeo_searchRedirectsPlaceholder", "Search source, target, or product...")}
              placeholder=${localizeTerm(this, "merchelloSeo_searchRedirectsPlaceholder", "Search source, target, or product...")}
              .value=${this._redirectSearch}
              @input=${(e: Event) => {
                this._redirectSearch = (e.target as HTMLInputElement).value;
                this._scheduleSearch("redirects");
              }}>
              <uui-icon name="icon-search" slot="prepend"></uui-icon>
              ${this._redirectSearch
                ? html`
                    <uui-button
                      slot="append"
                      compact
                      look="default"
                      label=${localizeTerm(this, "merchelloCommon_clear", "Clear")}
                      @click=${() => {
                        this._redirectSearch = "";
                        this._redirectPage = 1;
                        void this._loadRedirects();
                      }}>
                      <uui-icon name="icon-wrong"></uui-icon>
                    </uui-button>
                  `
                : nothing}
            </uui-input>
          </div>
          <uui-select
            label=${localizeTerm(this, "merchelloSeo_columnCode", "Code")}
            .options=${statusOptions}
            @change=${(e: Event) => {
              this._redirectStatusFilter = (e.target as HTMLSelectElement).value;
              this._redirectPage = 1;
              void this._loadRedirects();
            }}>
          </uui-select>
          <uui-select
            label=${localizeTerm(this, "merchelloSeo_columnOrigin", "Source")}
            .options=${originOptions}
            @change=${(e: Event) => {
              this._redirectOriginFilter = (e.target as HTMLSelectElement).value;
              this._redirectPage = 1;
              void this._loadRedirects();
            }}>
          </uui-select>
          <div class="header-actions">
            <uui-button
              look="secondary"
              label=${localizeTerm(this, "merchelloSeo_exportCsv", "Export CSV")}
              ?disabled=${this._isExporting}
              @click=${() => void this._exportRedirectsCsv()}>
              <uui-icon name="icon-download-alt"></uui-icon>
              ${localizeTerm(this, "merchelloSeo_exportCsv", "Export CSV")}
            </uui-button>
            ${canMutate
              ? html`
                  <uui-button
                    look="secondary"
                    label=${localizeTerm(this, "merchelloSeo_importCsv", "Import CSV")}
                    @click=${() => void this._openCsvImportModal()}>
                    <uui-icon name="icon-page-up"></uui-icon>
                    ${localizeTerm(this, "merchelloSeo_importCsv", "Import CSV")}
                  </uui-button>
                  <uui-button
                    look="primary"
                    color="positive"
                    label=${localizeTerm(this, "merchelloSeo_addRedirect", "Add Redirect")}
                    @click=${() => void this._openRedirectModal()}>
                    <uui-icon name="icon-add"></uui-icon>
                    ${localizeTerm(this, "merchelloSeo_addRedirect", "Add Redirect")}
                  </uui-button>
                `
              : nothing}
          </div>
        </div>
      </div>

      ${this._importResult
        ? (() => {
            const visibleErrors = this._showAllImportErrors
              ? this._importResult.errors
              : this._importResult.errors.slice(0, 10);
            const hasMoreReturned = !this._showAllImportErrors && this._importResult.errors.length > 10;
            const isServerTruncated = this._importResult.errorCount > this._importResult.errors.length;
            return html`
              <div class="import-result-banner ${this._importResult.errorCount > 0 || this._importResult.notProcessedCount > 0 ? "has-errors" : ""}" role="status">
                <div class="import-result-header">
                  <strong>${this._csvImportHeadline(this._importResult)}</strong>
                  <uui-button
                    compact
                    look="default"
                    label=${localizeTerm(this, "merchelloCommon_dismiss", "Dismiss")}
                    @click=${() => {
                      this._importResult = null;
                      this._showAllImportErrors = false;
                    }}>
                    <uui-icon name="icon-wrong"></uui-icon>
                  </uui-button>
                </div>
                <p>
                  ${localizeTerm(
                    this,
                    "merchelloSeo_csvImportSummary",
                    "Created: %0% · Updated: %1% · Skipped: %2% · Errors: %3%",
                    this._importResult.createdCount,
                    this._importResult.updatedCount,
                    this._importResult.skippedCount,
                    this._importResult.errorCount,
                  )}
                </p>
                ${this._importResult.notProcessedCount > 0
                  ? html`<p>
                      ${localizeTerm(
                        this,
                        "merchelloSeo_csvImportStoppedMessage",
                        "%0% rows were not imported. The redirects counted here are saved. Import the same file again to finish.",
                        this._importResult.notProcessedCount,
                      )}
                    </p>`
                  : nothing}
                ${visibleErrors.length > 0
                  ? html`
                      <ul class="import-errors">
                        ${visibleErrors.map((err) => html`<li>${err}</li>`)}
                      </ul>
                    `
                  : nothing}
                ${hasMoreReturned || isServerTruncated
                  ? html`
                      <div class="import-errors-footer">
                        <span>
                          ${localizeTerm(
                            this,
                            "merchelloSeo_csvImportErrorsTruncated",
                            "Showing %0% of %1% errors.",
                            visibleErrors.length,
                            this._importResult.errorCount,
                          )}
                        </span>
                        ${hasMoreReturned
                          ? html`
                              <uui-button
                                compact
                                look="secondary"
                                label=${localizeTerm(this, "merchelloSeo_showAllErrors", "Show all returned errors")}
                                @click=${() => {
                                  this._showAllImportErrors = true;
                                }}>
                                ${localizeTerm(this, "merchelloSeo_showAllErrors", "Show all returned errors")}
                              </uui-button>
                            `
                          : nothing}
                      </div>
                    `
                  : nothing}
              </div>
            `;
          })()
        : nothing}

      ${this._redirectsError
        ? html`<div class="error-banner" role="alert">${this._redirectsError}</div>`
        : nothing}

      ${this._isLoadingRedirects
        ? html`<div class="loader-wrap"><uui-loader></uui-loader></div>`
        : this._redirects.length === 0
          ? (() => {
              const hasRedirectFilters =
                Boolean(this._redirectSearch.trim()) ||
                this._redirectStatusFilter !== "all" ||
                this._redirectOriginFilter !== "all";
              return html`
                <merchello-empty-state
                  icon="icon-directions-alt"
                  headline=${localizeTerm(this, "merchelloSeo_activeRedirectsHeading", "Active Redirects")}
                  message=${hasRedirectFilters
                    ? localizeTerm(this, "merchelloSeo_noRedirectsFilteredEmpty", "No redirects match the current filter.")
                    : localizeTerm(this, "merchelloSeo_noRedirectsEmpty", "No active redirects configured.")}>
                  ${hasRedirectFilters
                    ? html`
                        <uui-button
                          slot="actions"
                          look="secondary"
                          label=${localizeTerm(this, "merchelloCommon_clearFilters", "Clear filters")}
                          @click=${this._clearRedirectFilters}>
                          ${localizeTerm(this, "merchelloCommon_clearFilters", "Clear filters")}
                        </uui-button>
                      `
                    : canMutate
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
              `;
            })()
          : html`
              <div class="table-container">
                <uui-table>
                  <uui-table-head>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloSeo_columnSourcePath", "From Path")}</uui-table-head-cell>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloSeo_columnTargetPath", "To Path")}</uui-table-head-cell>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloSeo_columnCode", "Code")}</uui-table-head-cell>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloSeo_columnLanguage", "Language")}</uui-table-head-cell>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloProducts_columnProduct", "Product")}</uui-table-head-cell>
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
                          ${r.productRootId
                            ? html`
                                <a class="product-link" href=${getProductSeoTabHref(r.productRootId)}>
                                  ${r.productName || localizeTerm(this, "merchelloProducts_columnProduct", "Product")}
                                </a>
                              `
                            : "—"}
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

              <merchello-pagination
                .state=${paginationState}
                @page-change=${(e: CustomEvent<PageChangeEventDetail>) => {
                  this._redirectPage = e.detail.page;
                  void this._loadRedirects();
                }}>
              </merchello-pagination>
            `}
    `;
  }

  override render() {
    const historyTabLabel = localizeTerm(this, "merchelloSeo_subTabHistory", "URL Change History");
    const redirectsTabLabel = localizeTerm(this, "merchelloSeo_subTabRedirects", "Active Redirects");

    return html`
      <umb-body-layout header-fit-height main-no-padding>
        <div class="layout-container">
          ${this._renderSitemapCard()}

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

          <uui-tab-group class="seo-tabs">
            <uui-tab
              label=${historyTabLabel}
              ?active=${this._activeTab === "history"}
              @click=${() => {
                this._activeTab = "history";
              }}>
              ${historyTabLabel}
              ${this._pendingTotalCount > 0
                ? html`<uui-badge slot="extra" class="tab-warning-badge" color="warning">${this._pendingTotalCount}</uui-badge>`
                : nothing}
            </uui-tab>
            <uui-tab
              label=${redirectsTabLabel}
              ?active=${this._activeTab === "redirects"}
              @click=${() => {
                this._activeTab = "redirects";
              }}>
              ${redirectsTabLabel}
              ${this._unfilteredRedirectTotalCount > 0
                ? html`<uui-badge slot="extra" color="default">${this._unfilteredRedirectTotalCount}</uui-badge>`
                : nothing}
            </uui-tab>
          </uui-tab-group>

          ${this._activeTab === "history" ? this._renderHistoryTab() : this._renderRedirectsTab()}
        </div>
      </umb-body-layout>
    `;
  }

  static override readonly styles = [
    collectionLayoutStyles,
    merchelloTableStyles,
    badgeStyles,
    css`
      :host {
        display: block;
        width: 100%;
      }

      .card-description {
        margin: 0 0 var(--uui-size-space-4);
        font-size: var(--uui-type-small-size);
        color: var(--uui-color-text-alt);
      }

      .sitemap-header-actions {
        display: flex;
        align-items: center;
        gap: var(--uui-size-space-2);
      }

      .error-banner-text {
        flex: 1;
      }

      .sitemap-url-bar {
        display: flex;
        align-items: center;
        flex-wrap: wrap;
        gap: var(--uui-size-space-2);
        padding: var(--uui-size-space-3);
        background: var(--uui-color-surface-alt);
        border: 1px solid var(--uui-color-border);
        border-radius: var(--uui-border-radius);
        margin-bottom: var(--uui-size-space-4);
      }

      .sitemap-url-bar code {
        font-family: var(--uui-font-monospace, monospace);
        font-size: var(--uui-type-small-size);
        word-break: break-all;
      }

      .sitemap-metrics {
        display: grid;
        grid-template-columns: repeat(auto-fit, minmax(150px, 1fr));
        gap: var(--uui-size-space-3);
      }

      .metric-card {
        display: flex;
        flex-direction: column;
        gap: 4px;
        padding: var(--uui-size-space-3);
        background: var(--uui-color-surface-alt);
        border-radius: var(--uui-border-radius);
      }

      .metric-label {
        font-size: var(--uui-type-small-size);
        color: var(--uui-color-text-alt);
      }

      .metric-value {
        font-size: 1.25rem;
        font-variant-numeric: tabular-nums;
      }

      .metric-date {
        font-size: 0.9375rem;
      }

      .excluded-breakdown {
        margin: var(--uui-size-space-3) 0 0;
        font-size: var(--uui-type-small-size);
        color: var(--uui-color-text-alt);
      }

      .seo-tabs {
        --uui-tab-divider: var(--uui-color-border);
        padding-top: 6px;
      }

      .seo-tabs uui-tab {
        position: relative;
        overflow: visible;
      }

      .seo-tabs uui-tab::part(button) {
        overflow: visible;
      }

      .tab-warning-badge {
        --uui-color-warning: var(--merchello-color-warning-status-background, #8a6500);
        --uui-color-warning-contrast: #fff;
      }

      .info-banner,
      .error-banner,
      .import-result-banner {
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

      .import-result-banner {
        flex-direction: column;
        align-items: flex-start;
        background: color-mix(in srgb, var(--uui-color-positive) 10%, var(--uui-color-surface));
        border-inline-start: 4px solid var(--uui-color-positive);
      }

      .import-result-banner.has-errors {
        background: color-mix(in srgb, var(--uui-color-warning) 14%, var(--uui-color-surface));
        border-inline-start-color: var(--merchello-color-warning-status-background, #8a6500);
      }

      .import-result-banner p {
        margin: 0;
      }

      .import-result-header {
        display: flex;
        align-items: center;
        justify-content: space-between;
        width: 100%;
        gap: var(--uui-size-space-2);
      }

      .import-errors {
        margin: var(--uui-size-space-2) 0 0;
        padding-inline-start: var(--uui-size-space-5);
      }

      .import-errors-footer {
        display: flex;
        align-items: center;
        flex-wrap: wrap;
        gap: var(--uui-size-space-3);
        margin-top: var(--uui-size-space-2);
        color: var(--uui-color-text-alt);
      }

      .loader-wrap {
        display: flex;
        justify-content: center;
        padding: var(--uui-size-space-6);
      }

      .product-link {
        font-weight: 600;
        color: var(--uui-color-interactive);
        text-decoration: none;
      }

      .product-link:hover {
        text-decoration: underline;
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

export default MerchelloProductSeoViewElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-product-seo-view": MerchelloProductSeoViewElement;
  }
}
