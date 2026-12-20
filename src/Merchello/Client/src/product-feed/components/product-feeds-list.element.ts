import { LitElement, css, html, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { UMB_CONFIRM_MODAL, UMB_MODAL_MANAGER_CONTEXT } from "@umbraco-cms/backoffice/modal";
import type { UmbModalManagerContext } from "@umbraco-cms/backoffice/modal";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import type { ProductFeedListItemDto } from "@product-feed/types/product-feed.types.js";
import { MERCHELLO_PRODUCT_FEED_VALIDATION_MODAL } from "@product-feed/modals/product-feed-validation-modal.token.js";
import type { PageChangeEventDetail, PaginationState } from "@shared/types/pagination.types.js";
import { MerchelloApi } from "@api/merchello-api.js";
import { getStoreSettings } from "@api/store-settings.js";
import { formatRelativeDate } from "@shared/utils/formatting.js";
import {
  getProductFeedCreateHref,
  getProductFeedDetailHref,
  navigateToProductFeedDetail,
} from "@shared/utils/navigation.js";
import "@shared/components/merchello-empty-state.element.js";
import "@shared/components/pagination.element.js";
import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import { MerchelloPermissionsController } from "@permissions/controllers/permissions.controller.js";
import { MERCHELLO_STORE_CHANGED_EVENT } from "@stores/services/active-store.store.js";
import { collectionLayoutStyles } from "@shared/styles/collection-layout.styles.js";
import { merchelloTableStyles } from "@shared/styles/table.styles.js";
import { localizeTerm } from "@localization/utils/localize.js";

type FeedStatusFilterTab = "all" | "enabled" | "disabled";
type FeedChannelFilter = "all" | "google-shopping" | "meta" | "tiktok" | "pinterest" | "openai";
type FeedHealthStatus = {
  label: string;
  color: "positive" | "warning" | "danger" | "default";
  title: string;
};

@customElement("merchello-product-feeds-list")
export class MerchelloProductFeedsListElement extends UmbElementMixin(LitElement) {
  @state() private _feeds: ProductFeedListItemDto[] = [];
  @state() private _isLoading = true;
  @state() private _errorMessage: string | null = null;
  @state() private _search = "";
  @state() private _filterTab: FeedStatusFilterTab = "all";
  @state() private _channelFilter: FeedChannelFilter = "all";
  @state() private _page = 1;
  @state() private _pageSize = 25;
  @state() private _isRebuildingId: string | null = null;
  @state() private _isDeletingId: string | null = null;

  private _searchDebounceTimer: ReturnType<typeof setTimeout> | null = null;
  #notificationContext?: UmbNotificationContext;
  #modalManager?: UmbModalManagerContext;
  #permissions = new MerchelloPermissionsController(this);
  #isConnected = false;
  #onStoreChanged = (): void => {
    if (this.#isConnected) {
      this._page = 1;
      void this._initialize();
    }
  };

  constructor() {
    super();
    this.consumeContext(UMB_NOTIFICATION_CONTEXT, (context) => {
      this.#notificationContext = context;
    });

    this.consumeContext(UMB_MODAL_MANAGER_CONTEXT, (context) => {
      this.#modalManager = context;
    });
  }

  override connectedCallback(): void {
    super.connectedCallback();
    this.#isConnected = true;
    window.addEventListener(MERCHELLO_STORE_CHANGED_EVENT, this.#onStoreChanged);
    this._initialize();
  }

  override disconnectedCallback(): void {
    window.removeEventListener(MERCHELLO_STORE_CHANGED_EVENT, this.#onStoreChanged);
    super.disconnectedCallback();
    this.#isConnected = false;
    if (this._searchDebounceTimer) {
      clearTimeout(this._searchDebounceTimer);
      this._searchDebounceTimer = null;
    }
  }

  private async _initialize(): Promise<void> {
    const settings = await getStoreSettings();
    if (!this.#isConnected) return;

    this._pageSize = settings.defaultPaginationPageSize;
    await this._loadFeeds();
  }

  private async _loadFeeds(): Promise<void> {
    this._isLoading = true;
    this._errorMessage = null;

    const { data, error } = await MerchelloApi.getProductFeeds();
    if (!this.#isConnected) return;

    if (error) {
      this._errorMessage = error.message;
      this._isLoading = false;
      return;
    }

    this._feeds = data ?? [];
    this._clampPage();
    this._isLoading = false;
  }

  private _clampPage(): void {
    const totalPages = Math.max(1, Math.ceil(this._getFilteredFeeds().length / this._pageSize));
    if (this._page > totalPages) {
      this._page = totalPages;
    }
  }

  private _clearAllFilters(): void {
    if (this._searchDebounceTimer) {
      clearTimeout(this._searchDebounceTimer);
      this._searchDebounceTimer = null;
    }
    this._search = "";
    this._filterTab = "all";
    this._channelFilter = "all";
    this._page = 1;
  }

  private _onSearchInput(event: Event): void {
    const value = (event.target as HTMLInputElement).value;
    if (this._searchDebounceTimer) {
      clearTimeout(this._searchDebounceTimer);
    }

    this._searchDebounceTimer = setTimeout(() => {
      this._search = value;
      this._page = 1;
    }, 250);
  }

  private _clearSearch(): void {
    if (this._searchDebounceTimer) {
      clearTimeout(this._searchDebounceTimer);
      this._searchDebounceTimer = null;
    }
    this._search = "";
    this._page = 1;
  }

  private _setFilter(tab: FeedStatusFilterTab): void {
    this._filterTab = tab;
    this._page = 1;
  }

  private _onChannelFilterChange(event: Event): void {
    const value = ((event.target as HTMLSelectElement).value || "all") as FeedChannelFilter;
    this._channelFilter = value;
    this._page = 1;
  }

  private _onPageChange(event: CustomEvent<PageChangeEventDetail>): void {
    this._page = event.detail.page;
  }

  private _getFilteredFeeds(): ProductFeedListItemDto[] {
    const search = this._search.trim().toLowerCase();

    return this._feeds.filter((feed) => {
      if (this._filterTab === "enabled" && !feed.isEnabled) return false;
      if (this._filterTab === "disabled" && feed.isEnabled) return false;
      if (this._channelFilter !== "all" && feed.channel !== this._channelFilter) return false;

      if (!search) return true;

      return (
        feed.name.toLowerCase().includes(search) ||
        feed.slug.toLowerCase().includes(search) ||
        feed.countryCode.toLowerCase().includes(search) ||
        feed.currencyCode.toLowerCase().includes(search) ||
        (feed.channelLabel ?? feed.channel ?? "").toLowerCase().includes(search) ||
        (feed.format ?? "").toLowerCase().includes(search)
      );
    });
  }

  private _getPagedFeeds(): ProductFeedListItemDto[] {
    const filtered = this._getFilteredFeeds();
    const totalPages = Math.max(1, Math.ceil(filtered.length / this._pageSize));
    const currentPage = Math.min(this._page, totalPages);
    const start = (currentPage - 1) * this._pageSize;
    return filtered.slice(start, start + this._pageSize);
  }

  private _getPaginationState(): PaginationState {
    const totalItems = this._getFilteredFeeds().length;
    const totalPages = Math.max(1, Math.ceil(totalItems / this._pageSize));
    const currentPage = Math.min(this._page, totalPages);

    return {
      page: currentPage,
      pageSize: this._pageSize,
      totalItems,
      totalPages,
    };
  }

  private async _rebuildFeed(feed: ProductFeedListItemDto, event: Event): Promise<void> {
    event.preventDefault();
    event.stopPropagation();

    this._isRebuildingId = feed.id;
    const { data, error } = await MerchelloApi.rebuildProductFeed(feed.id);
    if (!this.#isConnected) return;

    this._isRebuildingId = null;

    if (error || !data) {
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(this, "merchelloFeeds_rebuildFailedHeadline", "Rebuild failed"),
          message: error?.message ?? localizeTerm(this, "merchelloFeeds_rebuildFailedMessage", "Unable to rebuild feed."),
        },
      });
      return;
    }

    if (!data.success) {
      this.#notificationContext?.peek("warning", {
        data: {
          headline: localizeTerm(this, "merchelloFeeds_rebuildErrorHeadline", "Rebuild completed with error"),
          message: data.error ?? localizeTerm(this, "merchelloFeeds_rebuildFailedDefault", "Feed rebuild failed."),
        },
      });
    } else {
      const summary = feed.supportsPromotions
        ? localizeTerm(
            this,
            "merchelloFeeds_rebuildSummaryWithPromotions",
            "%0% products and %1% promotions generated.",
            data.productItemCount,
            data.promotionCount,
          )
        : data.productItemCount === 1
          ? localizeTerm(this, "merchelloFeeds_rebuildSummarySingular", "%0% product generated.", data.productItemCount)
          : localizeTerm(this, "merchelloFeeds_rebuildSummaryPlural", "%0% products generated.", data.productItemCount);
      this.#notificationContext?.peek("positive", {
        data: {
          headline: localizeTerm(this, "merchelloFeeds_rebuiltHeadline", "Feed rebuilt"),
          message: summary,
        },
      });
    }

    await this._loadFeeds();
  }

  private async _deleteFeed(feed: ProductFeedListItemDto, event: Event): Promise<void> {
    event.preventDefault();
    event.stopPropagation();

    const confirmed = await this._confirmDeleteFeed(feed);
    if (!confirmed) {
      return;
    }

    this._isDeletingId = feed.id;
    const { error } = await MerchelloApi.deleteProductFeed(feed.id);
    if (!this.#isConnected) return;

    this._isDeletingId = null;

    if (error) {
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(this, "merchelloFeeds_deleteFailedHeadline", "Delete failed"),
          message: error.message,
        },
      });
      return;
    }

    this.#notificationContext?.peek("positive", {
      data: {
        headline: localizeTerm(this, "merchelloFeeds_deletedHeadline", "Feed deleted"),
        message: localizeTerm(this, "merchelloFeeds_deletedMessage", '"%0%" was deleted.', feed.name),
      },
    });

    await this._loadFeeds();
  }

  private async _confirmDeleteFeed(feed: ProductFeedListItemDto): Promise<boolean> {
    if (!this.#modalManager) {
      this.#notificationContext?.peek("warning", {
        data: {
          headline: localizeTerm(this, "merchelloFeeds_actionUnavailableHeadline", "Action unavailable"),
          message: localizeTerm(
            this,
            "merchelloFeeds_deleteConfirmUnavailable",
            "Delete confirmation is not available right now. Refresh and try again.",
          ),
        },
      });
      return false;
    }

    const modalContext = this.#modalManager.open(this, UMB_CONFIRM_MODAL, {
      data: {
        headline: localizeTerm(this, "merchelloFeeds_deleteFeedHeadline", "Delete product feed"),
        content: localizeTerm(this, "merchelloFeeds_deleteFeedConfirm", 'Delete "%0%"? This cannot be undone.', feed.name),
        confirmLabel: localizeTerm(this, "merchelloCommon_delete", "Delete"),
        color: "danger",
      },
    });

    try {
      await modalContext.onSubmit();
      return true;
    } catch {
      return false;
    }
  }

  private async _validateFeed(feed: ProductFeedListItemDto, event: Event): Promise<void> {
    event.preventDefault();
    event.stopPropagation();

    if (!this.#modalManager) {
      return;
    }

    const modal = this.#modalManager.open(this, MERCHELLO_PRODUCT_FEED_VALIDATION_MODAL, {
      data: {
        feedId: feed.id,
        feedName: feed.name,
      },
    });

    await modal.onSubmit().catch(() => undefined);
  }

  private _handleRowKeydown(event: KeyboardEvent, feed: ProductFeedListItemDto): void {
    if (event.key !== "Enter" && event.key !== " ") {
      return;
    }
    event.preventDefault();
    navigateToProductFeedDetail(feed.id);
  }

  private _renderLoading(): unknown {
    return html`<div class="loading"><uui-loader></uui-loader></div>`;
  }

  private _renderError(): unknown {
    return html`
      <div class="error-banner" role="alert">
        <uui-icon name="icon-alert"></uui-icon>
        <span>${this._errorMessage}</span>
        <uui-button
          look="secondary"
          label=${localizeTerm(this, "merchelloFeeds_retryLoadingFeeds", "Retry loading product feeds")}
          @click=${() => this._loadFeeds()}>
          ${localizeTerm(this, "merchelloCommon_retry", "Retry")}
        </uui-button>
      </div>
    `;
  }

  private _renderEmpty(): unknown {
    const hasFilters =
      this._search.trim().length > 0 ||
      this._filterTab !== "all" ||
      this._channelFilter !== "all";

    if (hasFilters) {
      return html`
        <merchello-empty-state
          icon="icon-search"
          headline=${localizeTerm(this, "merchelloFeeds_noMatchingHeadline", "No matching feeds")}
          message=${localizeTerm(this, "merchelloFeeds_noMatchingMessage", "Try adjusting your search or filters.")}>
          <uui-button
            slot="actions"
            look="secondary"
            label=${localizeTerm(this, "merchelloCommon_clearFilters", "Clear filters")}
            @click=${this._clearAllFilters}>
            ${localizeTerm(this, "merchelloCommon_clearFilters", "Clear filters")}
          </uui-button>
        </merchello-empty-state>
      `;
    }

    return html`
      <merchello-empty-state
        icon="icon-rss"
        headline=${localizeTerm(this, "merchelloFeeds_emptyHeadline", "No product feeds created")}
        message=${localizeTerm(
          this,
          "merchelloFeeds_emptyMessage",
          "Create a Google Shopping, Meta, TikTok, Pinterest, or OpenAI ChatGPT Shopping product feed.",
        )}>
      </merchello-empty-state>
    `;
  }

  private _getFeedEndpointPath(feed: ProductFeedListItemDto): string {
    return feed.endpointPath || `/api/merchello/feeds/${feed.slug}.${feed.format || "xml"}`;
  }

  private _getFeedHealthStatus(feed: ProductFeedListItemDto): FeedHealthStatus {
    if (feed.lastGenerationError) {
      return {
        label: localizeTerm(this, "merchelloStatus_error", "Error"),
        color: "danger",
        title: feed.lastGenerationError,
      };
    }

    if (!feed.lastGeneratedUtc) {
      return {
        label: localizeTerm(this, "merchelloFeeds_healthNotGenerated", "Not Generated"),
        color: "default",
        title: localizeTerm(this, "merchelloFeeds_healthNotGeneratedTooltip", "No generation run has completed yet."),
      };
    }

    return {
      label: localizeTerm(this, "merchelloStatus_healthy", "Healthy"),
      color: "positive",
      title: localizeTerm(
        this,
        "merchelloFeeds_healthHealthyTooltip",
        "Last generation completed without recorded errors.",
      ),
    };
  }

  private _renderFeedRow(feed: ProductFeedListItemDto): unknown {
    const isRebuilding = this._isRebuildingId === feed.id;
    const isDeleting = this._isDeletingId === feed.id;
    const healthStatus = this._getFeedHealthStatus(feed);
    const feedPath = this._getFeedEndpointPath(feed);

    return html`
      <uui-table-row
        class="clickable"
        tabindex="0"
        @click=${() => navigateToProductFeedDetail(feed.id)}
        @keydown=${(event: KeyboardEvent) => this._handleRowKeydown(event, feed)}>
        <uui-table-cell>
          <div class="feed-name-block">
            <a
              class="feed-name"
              href=${getProductFeedDetailHref(feed.id)}
              @click=${(event: Event) => event.stopPropagation()}>
              ${feed.name}
            </a>
            <span class="feed-slug">${feedPath}</span>
          </div>
        </uui-table-cell>
        <uui-table-cell>
          <div class="channel-tags">
            <uui-tag look="secondary">
              ${feed.channelLabel || feed.channel}
            </uui-tag>
            <uui-tag look="secondary">
              ${(feed.format || "xml").toUpperCase()}
            </uui-tag>
          </div>
        </uui-table-cell>
        <uui-table-cell>${feed.countryCode}</uui-table-cell>
        <uui-table-cell>${feed.currencyCode}</uui-table-cell>
        <uui-table-cell>${feed.languageCode}</uui-table-cell>
        <uui-table-cell>
          <uui-tag color=${feed.isEnabled ? "positive" : "default"}>
            ${feed.isEnabled
              ? localizeTerm(this, "merchelloStatus_enabled", "Enabled")
              : localizeTerm(this, "merchelloStatus_disabled", "Disabled")}
          </uui-tag>
        </uui-table-cell>
        <uui-table-cell>
          ${feed.lastGeneratedUtc ? formatRelativeDate(feed.lastGeneratedUtc) : localizeTerm(this, "merchelloCommon_never", "Never")}
        </uui-table-cell>
        <uui-table-cell>
          <div class="snapshot-tags">
            <uui-tag
              color=${feed.hasProductSnapshot ? "positive" : "default"}
              title=${localizeTerm(this, "merchelloFeeds_productsSnapshotTooltip", "Products feed snapshot")}>
              ${feed.hasProductSnapshot
                ? localizeTerm(this, "merchelloFeeds_productsReady", "Products Ready")
                : localizeTerm(this, "merchelloFeeds_productsMissing", "Products Missing")}
            </uui-tag>
            ${feed.supportsPromotions
              ? html`
                  <uui-tag
                    color=${feed.hasPromotionsSnapshot ? "positive" : "default"}
                    title=${localizeTerm(this, "merchelloFeeds_promotionsSnapshotTooltip", "Promotions XML snapshot")}>
                    ${feed.hasPromotionsSnapshot
                      ? localizeTerm(this, "merchelloFeeds_promotionsReady", "Promotions Ready")
                      : localizeTerm(this, "merchelloFeeds_promotionsMissing", "Promotions Missing")}
                  </uui-tag>
                `
              : nothing}
          </div>
        </uui-table-cell>
        <uui-table-cell>
          <uui-tag color=${healthStatus.color} title=${healthStatus.title}>
            ${healthStatus.label}
          </uui-tag>
        </uui-table-cell>
        <uui-table-cell>
          <div class="actions">
            <uui-button
              compact
              look="secondary"
              href=${getProductFeedDetailHref(feed.id)}
              title=${localizeTerm(this, "merchelloFeeds_editFeedTooltip", "Edit feed")}
              label=${localizeTerm(this, "merchelloFeeds_editFeedAria", "Edit %0%", feed.name)}
              @click=${(event: Event) => event.stopPropagation()}>
              <uui-icon name=${this.#permissions.has(MERCHELLO_PERMISSIONS.catalogWrite) ? "icon-edit" : "icon-eye"}></uui-icon>
            </uui-button>
            ${this.#permissions.has(MERCHELLO_PERMISSIONS.catalogWrite)
              ? html`
                  <uui-button
                    compact
                    look="secondary"
                    ?disabled=${isRebuilding}
                    @click=${(event: Event) => this._rebuildFeed(feed, event)}
                    title=${localizeTerm(this, "merchelloFeeds_rebuildFeedTooltip", "Rebuild feed")}
                    label=${localizeTerm(this, "merchelloFeeds_rebuildFeedAria", "Rebuild %0%", feed.name)}>
                    <uui-icon name=${isRebuilding ? "icon-hourglass" : "icon-sync"}></uui-icon>
                  </uui-button>
                `
              : nothing}
            <uui-button
              compact
              look="secondary"
              @click=${(event: Event) => this._validateFeed(feed, event)}
              title=${localizeTerm(this, "merchelloFeeds_validateFeedTooltip", "Validate feed")}
              label=${localizeTerm(this, "merchelloFeeds_validateFeedAria", "Validate %0%", feed.name)}>
              <uui-icon name="icon-search"></uui-icon>
            </uui-button>
            ${this.#permissions.has(MERCHELLO_PERMISSIONS.catalogDelete)
              ? html`
                  <uui-button
                    compact
                    look="secondary"
                    color="danger"
                    ?disabled=${isDeleting}
                    @click=${(event: Event) => this._deleteFeed(feed, event)}
                    title=${localizeTerm(this, "merchelloFeeds_deleteFeedTooltip", "Delete feed")}
                    label=${localizeTerm(this, "merchelloFeeds_deleteFeedAria", "Delete %0%", feed.name)}>
                    <uui-icon name=${isDeleting ? "icon-hourglass" : "icon-trash"}></uui-icon>
                  </uui-button>
                `
              : nothing}
          </div>
        </uui-table-cell>
      </uui-table-row>
    `;
  }

  private _renderTable(): unknown {
    const pageFeeds = this._getPagedFeeds();

    if (pageFeeds.length === 0) {
      return this._renderEmpty();
    }

    return html`
      <div class="table-container">
        <uui-table>
          <uui-table-head>
            <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_name", "Name")}</uui-table-head-cell>
            <uui-table-head-cell>${localizeTerm(this, "merchelloFeeds_columnChannelFormat", "Channel & Format")}</uui-table-head-cell>
            <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_country", "Country")}</uui-table-head-cell>
            <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_currency", "Currency")}</uui-table-head-cell>
            <uui-table-head-cell>${localizeTerm(this, "merchelloFeeds_columnLang", "Lang")}</uui-table-head-cell>
            <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_status", "Status")}</uui-table-head-cell>
            <uui-table-head-cell>${localizeTerm(this, "merchelloFeeds_columnLastGenerated", "Last Generated")}</uui-table-head-cell>
            <uui-table-head-cell>${localizeTerm(this, "merchelloFeeds_columnSnapshots", "Snapshots")}</uui-table-head-cell>
            <uui-table-head-cell>${localizeTerm(this, "merchelloFeeds_columnHealth", "Health")}</uui-table-head-cell>
            <uui-table-head-cell class="actions-header">${localizeTerm(this, "merchelloCommon_actions", "Actions")}</uui-table-head-cell>
          </uui-table-head>
          ${pageFeeds.map((feed) => this._renderFeedRow(feed))}
        </uui-table>
      </div>
    `;
  }

  override render() {
    const pagination = this._getPaginationState();

    return html`
      <umb-body-layout header-fit-height main-no-padding>
        <div class="product-feeds-container layout-container">
          <div class="filters">
            <div class="filters-top">
              <div class="search-box">
                <uui-input
                  type="search"
                  label=${localizeTerm(this, "merchelloFeeds_searchLabel", "Search feeds")}
                  .value=${this._search}
                  placeholder=${localizeTerm(
                    this,
                    "merchelloFeeds_searchPlaceholder",
                    "Search by name, slug, channel, format, country, or currency",
                  )}
                  @input=${this._onSearchInput}>
                  <uui-icon slot="prepend" name="icon-search"></uui-icon>
                  ${this._search
                    ? html`
                        <uui-button
                          slot="append"
                          compact
                          look="secondary"
                          label=${localizeTerm(this, "merchelloFeeds_clearSearch", "Clear search")}
                          @click=${this._clearSearch}>
                          <uui-icon name="icon-wrong"></uui-icon>
                        </uui-button>
                      `
                    : nothing}
                </uui-input>
              </div>
              <div class="channel-filter">
                <uui-select
                  label=${localizeTerm(this, "merchelloFeeds_filterByChannel", "Filter by channel")}
                  .options=${[
                    {
                      name: localizeTerm(this, "merchelloFeeds_allChannels", "All channels"),
                      value: "all",
                      selected: this._channelFilter === "all",
                    },
                    {
                      name: localizeTerm(this, "merchelloFeeds_channelGoogleShopping", "Google Shopping"),
                      value: "google-shopping",
                      selected: this._channelFilter === "google-shopping",
                    },
                    {
                      name: localizeTerm(this, "merchelloFeeds_channelMeta", "Meta"),
                      value: "meta",
                      selected: this._channelFilter === "meta",
                    },
                    {
                      name: localizeTerm(this, "merchelloFeeds_channelTikTok", "TikTok"),
                      value: "tiktok",
                      selected: this._channelFilter === "tiktok",
                    },
                    {
                      name: localizeTerm(this, "merchelloFeeds_channelPinterest", "Pinterest"),
                      value: "pinterest",
                      selected: this._channelFilter === "pinterest",
                    },
                    {
                      name: localizeTerm(this, "merchelloFeeds_channelOpenAi", "OpenAI"),
                      value: "openai",
                      selected: this._channelFilter === "openai",
                    },
                  ]}
                  @change=${this._onChannelFilterChange}>
                </uui-select>
              </div>
              ${this.#permissions.has(MERCHELLO_PERMISSIONS.catalogWrite)
                ? html`
                    <div class="header-actions">
                      <uui-button
                        look="primary"
                        color="positive"
                        label=${localizeTerm(this, "merchelloFeeds_createFeed", "Create feed")}
                        href=${getProductFeedCreateHref()}>
                        ${localizeTerm(this, "merchelloFeeds_createFeed", "Create feed")}
                      </uui-button>
                    </div>
                  `
                : nothing}
            </div>

            <uui-tab-group class="tabs">
              <uui-tab
                label=${localizeTerm(this, "merchelloCommon_all", "All")}
                ?active=${this._filterTab === "all"}
                @click=${() => this._setFilter("all")}>
                ${localizeTerm(this, "merchelloCommon_all", "All")}
              </uui-tab>
              <uui-tab
                label=${localizeTerm(this, "merchelloCommon_enabled", "Enabled")}
                ?active=${this._filterTab === "enabled"}
                @click=${() => this._setFilter("enabled")}>
                ${localizeTerm(this, "merchelloCommon_enabled", "Enabled")}
              </uui-tab>
              <uui-tab
                label=${localizeTerm(this, "merchelloCommon_disabled", "Disabled")}
                ?active=${this._filterTab === "disabled"}
                @click=${() => this._setFilter("disabled")}>
                ${localizeTerm(this, "merchelloCommon_disabled", "Disabled")}
              </uui-tab>
            </uui-tab-group>
          </div>

          ${this._isLoading
            ? this._renderLoading()
            : this._errorMessage
              ? this._renderError()
              : this._renderTable()}

          ${!this._isLoading && pagination.totalItems > 0
            ? html`
                <merchello-pagination
                  .state=${pagination}
                  @page-change=${this._onPageChange}>
                </merchello-pagination>
              `
            : nothing}
        </div>
      </umb-body-layout>
    `;
  }

  static override styles = [
    collectionLayoutStyles,
    merchelloTableStyles,
    css`
    :host {
      display: block;
      height: 100%;
      background: var(--uui-color-background);
    }

    .search-box {
      flex: 1;
      max-width: 520px;
    }

    .search-box uui-input {
      width: 100%;
    }

    .channel-filter {
      min-width: 190px;
    }

    .channel-filter uui-select {
      width: 100%;
    }

    .table-container {
      margin-bottom: var(--uui-size-space-4);
    }

    uui-table-head-cell,
    uui-table-cell {
      white-space: nowrap;
      vertical-align: middle;
    }

    .actions-header {
      text-align: end;
    }

    .feed-name-block {
      display: flex;
      flex-direction: column;
      gap: 2px;
    }

    .feed-name {
      color: var(--uui-color-interactive);
      font-weight: 600;
      text-decoration: none;
    }

    .feed-name:hover {
      text-decoration: underline;
    }

    .feed-slug {
      font-family: var(--uui-font-monospace);
      font-size: var(--uui-type-small-size);
      color: var(--uui-color-text-alt);
    }

    .snapshot-tags,
    .channel-tags {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-1);
      flex-wrap: wrap;
    }

    .snapshot-tags uui-tag {
      white-space: nowrap;
    }

    .actions {
      display: flex;
      gap: 4px;
      justify-content: flex-end;
    }

    .loading {
      display: flex;
      justify-content: center;
      padding: var(--uui-size-space-6);
    }

    .error-banner {
      display: flex;
      gap: var(--uui-size-space-3);
      align-items: center;
      flex-wrap: wrap;
      padding: var(--uui-size-space-4);
      background: var(--uui-color-danger-standalone);
      color: var(--uui-color-danger-contrast);
      border-radius: var(--uui-border-radius);
    }

    .error-banner span {
      flex: 1;
    }

    @media (max-width: 900px) {
      .header-actions {
        justify-content: flex-start;
      }
    }
  `,
  ];
}

export default MerchelloProductFeedsListElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-product-feeds-list": MerchelloProductFeedsListElement;
  }
}
