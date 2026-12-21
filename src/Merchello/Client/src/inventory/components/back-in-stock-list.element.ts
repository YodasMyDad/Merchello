import { LitElement, html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import { UMB_CONFIRM_MODAL, UMB_MODAL_MANAGER_CONTEXT } from "@umbraco-cms/backoffice/modal";
import type { UmbModalManagerContext } from "@umbraco-cms/backoffice/modal";
import {
  MerchelloApi,
  type BackInStockSubscriptionDto,
  type BackInStockSummaryDto,
} from "@api/merchello-api.js";
import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import { MerchelloPermissionsController } from "@permissions/controllers/permissions.controller.js";
import {
  ALL_STORES_TOKEN,
  getActiveStoreId,
  MERCHELLO_STORE_CHANGED_EVENT,
} from "@stores/services/active-store.store.js";
import {
  getEmailsListHref,
  getProductDetailHref,
  getStoreSettingsTabHref,
  getVariantDetailHref,
} from "@shared/utils/navigation.js";
import { formatDateTime, formatNumber } from "@shared/utils/formatting.js";
import { badgeStyles } from "@shared/styles/badge.styles.js";
import { collectionLayoutStyles } from "@shared/styles/collection-layout.styles.js";
import { merchelloTableStyles } from "@shared/styles/table.styles.js";
import { localizeStatusLabel, localizeTerm } from "@localization/utils/localize.js";
import "@shared/components/merchello-empty-state.element.js";
import "@shared/components/pagination.element.js";
import type { PageChangeEventDetail, PaginationState } from "@shared/types/pagination.types.js";

type StatusFilter = "all" | "Active" | "Notified" | "Unsubscribed" | "Expired";

@customElement("merchello-back-in-stock-list")
export class MerchelloBackInStockListElement extends UmbElementMixin(LitElement) {
  @state() private _summary: BackInStockSummaryDto | null = null;
  @state() private _items: BackInStockSubscriptionDto[] = [];
  @state() private _isLoading = true;
  @state() private _error: string | null = null;
  @state() private _statusFilter: StatusFilter = "Active";
  @state() private _productFilterId = "";
  @state() private _search = "";
  @state() private _page = 1;
  @state() private _pageSize = 25;
  @state() private _totalItems = 0;
  @state() private _totalPages = 1;
  @state() private _isProcessing = false;
  @state() private _deletingId: string | null = null;
  @state() private _isAllStores = false;

  #notificationContext?: UmbNotificationContext;
  #modalManager?: UmbModalManagerContext;
  #permissions = new MerchelloPermissionsController(this);
  #requestId = 0;
  #searchTimer: ReturnType<typeof setTimeout> | null = null;

  private readonly _onStoreChanged = (): void => {
    this._syncStoreScope();
    this._productFilterId = "";
    this._page = 1;
    void this._loadAll();
  };

  private _syncStoreScope(): void {
    this._isAllStores = (getActiveStoreId() ?? "").toLowerCase() === ALL_STORES_TOKEN;
  }

  constructor() {
    super();
    this.consumeContext(UMB_NOTIFICATION_CONTEXT, (ctx) => {
      this.#notificationContext = ctx;
    });
    this.consumeContext(UMB_MODAL_MANAGER_CONTEXT, (ctx) => {
      this.#modalManager = ctx;
    });
  }

  override connectedCallback(): void {
    super.connectedCallback();
    this._syncStoreScope();
    window.addEventListener(MERCHELLO_STORE_CHANGED_EVENT, this._onStoreChanged);
    void this._loadAll();
  }

  override disconnectedCallback(): void {
    window.removeEventListener(MERCHELLO_STORE_CHANGED_EVENT, this._onStoreChanged);
    if (this.#searchTimer !== null) {
      clearTimeout(this.#searchTimer);
      this.#searchTimer = null;
    }
    super.disconnectedCallback();
  }

  private get _hasActiveFilters(): boolean {
    if (this._search.trim() || this._productFilterId) {
      return true;
    }
    if (this._statusFilter === "all") {
      return false;
    }
    // Default Active filter should show the clean initial empty state when the store has zero subscribers.
    if (
      this._statusFilter === "Active" &&
      this._summary &&
      this._summary.activeCount === 0 &&
      this._summary.notifiedLast30DaysCount === 0
    ) {
      return false;
    }
    return true;
  }

  private async _loadAll(): Promise<void> {
    const reqId = ++this.#requestId;
    this._isLoading = true;
    this._error = null;

    const [summaryRes, listRes] = await Promise.all([
      MerchelloApi.getBackInStockSummary(),
      MerchelloApi.getBackInStockSubscriptions({
        status: this._statusFilter === "all" ? undefined : this._statusFilter,
        productId: this._productFilterId || undefined,
        search: this._search.trim() || undefined,
        page: this._page,
        pageSize: this._pageSize,
      }),
    ]);

    if (!this.isConnected || reqId !== this.#requestId) return;
    this._isLoading = false;

    if (summaryRes.data) {
      this._summary = summaryRes.data;
    }

    if (listRes.error) {
      this._error = listRes.error.message;
      this._items = [];
      return;
    }

    if (listRes.data) {
      this._items = listRes.data.items;
      this._page = listRes.data.pageIndex ?? this._page;
      this._totalItems = listRes.data.totalItems;
      this._totalPages = Math.max(1, listRes.data.totalPages);
    }
  }

  private _handleSearchInput(e: Event): void {
    const value = (e.target as HTMLInputElement).value;
    this._search = value;
    if (this.#searchTimer !== null) {
      clearTimeout(this.#searchTimer);
    }
    this.#searchTimer = setTimeout(() => {
      this.#searchTimer = null;
      this._page = 1;
      void this._loadAll();
    }, 250);
  }

  private _clearSearch(): void {
    if (this.#searchTimer !== null) {
      clearTimeout(this.#searchTimer);
      this.#searchTimer = null;
    }
    this._search = "";
    this._page = 1;
    void this._loadAll();
  }

  private _clearAllFilters(): void {
    if (this.#searchTimer !== null) {
      clearTimeout(this.#searchTimer);
      this.#searchTimer = null;
    }
    this._search = "";
    this._productFilterId = "";
    this._statusFilter = "all";
    this._page = 1;
    void this._loadAll();
  }

  private _handleStatusChange(e: Event): void {
    this._statusFilter = (e.target as HTMLSelectElement).value as StatusFilter;
    this._page = 1;
    void this._loadAll();
  }

  private _selectWaitingProduct(productId: string): void {
    this._productFilterId = this._productFilterId === productId ? "" : productId;
    this._page = 1;
    void this._loadAll();
  }

  private _handlePageChange(e: CustomEvent<PageChangeEventDetail>): void {
    this._page = e.detail.page;
    void this._loadAll();
  }

  private async _handleProcessNow(): Promise<void> {
    if (this._isProcessing || this._isAllStores) return;
    this._isProcessing = true;
    const { data, error } = await MerchelloApi.processBackInStockNow();
    if (!this.isConnected) return;
    this._isProcessing = false;

    if (error) {
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(this, "merchelloWarehouses_waitlistProcessFailed", "Failed to process waitlist"),
          message: error.message,
        },
      });
      return;
    }

    const count = data?.notifiedCount ?? 0;
    this.#notificationContext?.peek("positive", {
      data: {
        headline: localizeTerm(this, "merchelloWarehouses_waitlistProcessed", "Restock alerts processed"),
        message:
          count > 0
            ? localizeTerm(
                this,
                "merchelloWarehouses_waitlistProcessedCount",
                "Sent %0% back-in-stock notification email(s).",
                count,
              )
            : localizeTerm(
                this,
                "merchelloWarehouses_waitlistProcessedNone",
                "No restocked products currently have eligible waiting subscribers.",
              ),
      },
    });
    await this._loadAll();
  }

  private async _handleDelete(item: BackInStockSubscriptionDto): Promise<void> {
    if (this._deletingId || this._isAllStores) return;
    if (!this.#modalManager) {
      this.#notificationContext?.peek("warning", {
        data: {
          headline: localizeTerm(this, "merchelloStatus_error", "Error"),
          message: localizeTerm(
            this,
            "merchelloWarehouses_deleteConfirmUnavailable",
            "Delete confirmation is unavailable right now. Refresh and try again.",
          ),
        },
      });
      return;
    }

    const modal = this.#modalManager.open(this, UMB_CONFIRM_MODAL, {
      data: {
        headline: localizeTerm(this, "merchelloWarehouses_deleteSubscriptionHeadline", "Remove Waitlist Subscription"),
        content: localizeTerm(
          this,
          "merchelloWarehouses_deleteSubscriptionConfirm",
          'Remove %0% from the waitlist for "%1%"? This action cannot be undone.',
          item.email,
          item.productName,
        ),
        confirmLabel: localizeTerm(this, "merchelloCommon_delete", "Delete"),
        color: "danger",
      },
    });
    try {
      await modal.onSubmit();
    } catch {
      return;
    }

    this._deletingId = item.id;
    const { error } = await MerchelloApi.deleteBackInStockSubscription(item.id);
    if (!this.isConnected) return;
    this._deletingId = null;

    if (error) {
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(this, "merchelloWarehouses_deleteSubscriptionFailed", "Failed to remove subscription"),
          message: error.message,
        },
      });
      return;
    }

    this.#notificationContext?.peek("positive", {
      data: {
        headline: localizeTerm(this, "merchelloWarehouses_subscriptionRemoved", "Subscription removed"),
        message: item.email,
      },
    });
    await this._loadAll();
  }

  private _renderConfigurationWarnings(): unknown {
    const warnings: unknown[] = [];

    if (this._summary && !this._summary.isEnabled) {
      warnings.push(html`
        <div class="warning-banner" role="status">
          <uui-icon name="icon-alert"></uui-icon>
          <div class="warning-body">
            <strong>
              ${localizeTerm(
                this,
                "merchelloWarehouses_waitlistDisabledHeadline",
                "Back-in-stock waitlist is disabled for this store",
              )}
            </strong>
            <span>
              ${localizeTerm(
                this,
                "merchelloWarehouses_waitlistDisabledMessage",
                "Enable it in Store Settings so shoppers can subscribe on out-of-stock products and receive restock alerts.",
              )}
            </span>
          </div>
          <uui-button
            compact
            look="secondary"
            href=${getStoreSettingsTabHref("general")}
            label=${localizeTerm(this, "merchelloWarehouses_openStoreSettings", "Store Settings")}
          >
            ${localizeTerm(this, "merchelloWarehouses_openStoreSettings", "Store Settings")}
          </uui-button>
        </div>
      `);
    } else if (this._summary && this._summary.hasEnabledEmailTemplate === false) {
      warnings.push(html`
        <div class="warning-banner" role="status">
          <uui-icon name="icon-alert"></uui-icon>
          <div class="warning-body">
            <strong>
              ${localizeTerm(
                this,
                "merchelloWarehouses_waitlistNoEmailTemplateHeadline",
                "Back-in-stock email template is not enabled",
              )}
            </strong>
            <span>
              ${localizeTerm(
                this,
                "merchelloWarehouses_waitlistNoEmailTemplateMessage",
                "Waiting subscribers will remain active until an enabled Back-in-Stock email template is configured in Emails.",
              )}
            </span>
          </div>
          <uui-button
            compact
            look="secondary"
            href=${getEmailsListHref()}
            label=${localizeTerm(this, "merchelloWarehouses_configureEmail", "Configure Email")}
          >
            ${localizeTerm(this, "merchelloWarehouses_configureEmail", "Configure Email")}
          </uui-button>
        </div>
      `);
    }

    if (this._isAllStores) {
      warnings.push(html`
        <div class="info-banner" role="status">
          <uui-icon name="icon-info"></uui-icon>
          <div class="warning-body">
            <span>
              ${localizeTerm(
                this,
                "merchelloWarehouses_waitlistAllStoresGuard",
                "Select a specific store in the sidebar to run a manual restock sweep or remove waitlist subscriptions.",
              )}
            </span>
          </div>
        </div>
      `);
    }

    return warnings.length > 0 ? html`<div class="warnings-stack">${warnings}</div>` : nothing;
  }

  private _renderSummaryCards(): unknown {
    if (!this._summary) return nothing;
    return html`
      <div class="kpi-grid">
        <uui-box>
          <div class="kpi-label">${localizeTerm(this, "merchelloWarehouses_waitlistActiveSubscribers", "Active Subscribers")}</div>
          <div class="kpi-value">${formatNumber(this._summary.activeCount, 0)}</div>
        </uui-box>
        <uui-box>
          <div class="kpi-label">${localizeTerm(this, "merchelloWarehouses_waitlistProductsWaiting", "Products with Demand")}</div>
          <div class="kpi-value">${formatNumber(this._summary.uniqueProductsWaitingCount, 0)}</div>
        </uui-box>
        <uui-box>
          <div class="kpi-label">${localizeTerm(this, "merchelloWarehouses_waitlistNotified30d", "Notified (Last 30 Days)")}</div>
          <div class="kpi-value">${formatNumber(this._summary.notifiedLast30DaysCount, 0)}</div>
        </uui-box>
      </div>
    `;
  }

  private _renderTopWaitingProducts(): unknown {
    const top = this._summary?.topWaitingProducts ?? [];
    if (top.length === 0) return nothing;
    return html`
      <uui-box headline=${localizeTerm(this, "merchelloWarehouses_waitlistTopDemand", "Top Waitlisted Products")}>
        <div class="top-products-list">
          ${top.map((prod) => {
            const isSelected = this._productFilterId === prod.productId;
            return html`
              <button
                type="button"
                class="top-product-chip ${isSelected ? "selected" : ""}"
                aria-pressed=${isSelected ? "true" : "false"}
                @click=${() => this._selectWaitingProduct(prod.productId)}>
                <span class="chip-name">${prod.productName}${prod.variantName ? ` (${prod.variantName})` : ""}</span>
                <span class="chip-count">${formatNumber(prod.activeSubscriberCount, 0)}</span>
              </button>
            `;
          })}
          ${this._productFilterId
            ? html`
                <uui-button
                  look="secondary"
                  compact
                  label=${localizeTerm(this, "merchelloCommon_clearFilter", "Clear filter")}
                  @click=${() => {
                    this._productFilterId = "";
                    this._page = 1;
                    void this._loadAll();
                  }}>
                  ${localizeTerm(this, "merchelloCommon_clearFilter", "Clear filter")}
                </uui-button>
              `
            : nothing}
        </div>
      </uui-box>
    `;
  }

  override render() {
    const canWrite = this.#permissions.has(MERCHELLO_PERMISSIONS.catalogWrite);
    const pagination: PaginationState = {
      page: this._page,
      pageSize: this._pageSize,
      totalItems: this._totalItems,
      totalPages: this._totalPages,
    };

    return html`
      <umb-body-layout header-fit-height main-no-padding>
        <div class="layout-container">
          ${this._renderConfigurationWarnings()}
          <div class="info-banner" role="note">
            <uui-icon name="icon-info"></uui-icon>
            <div class="warning-body">
              <span>
                ${localizeTerm(
                  this,
                  "merchelloWarehouses_waitlistAutomaticInfo",
                  'Back-in-stock emails send automatically whenever restocked inventory meets your store threshold. Use "Process Restock Alerts" to run an immediate manual sweep.',
                )}
              </span>
            </div>
          </div>
          ${this._renderSummaryCards()}
          ${this._renderTopWaitingProducts()}

          <div class="filters">
            <div class="filters-top">
              <div class="search-box">
                <uui-input
                  type="search"
                  label=${localizeTerm(this, "merchelloWarehouses_waitlistSearchLabel", "Search email, product, or SKU")}
                  placeholder=${localizeTerm(this, "merchelloWarehouses_waitlistSearchPlaceholder", "Search email, product, or SKU...")}
                  .value=${this._search}
                  @input=${this._handleSearchInput}
                  @keydown=${(e: KeyboardEvent) => {
                    if (e.key === "Enter") {
                      if (this.#searchTimer !== null) {
                        clearTimeout(this.#searchTimer);
                        this.#searchTimer = null;
                      }
                      this._page = 1;
                      void this._loadAll();
                    }
                  }}
                >
                  <uui-icon slot="prepend" name="icon-search"></uui-icon>
                  ${this._search
                    ? html`
                        <uui-button
                          slot="append"
                          compact
                          look="secondary"
                          label=${localizeTerm(this, "merchelloCommon_clear", "Clear")}
                          @click=${this._clearSearch}
                        >
                          <uui-icon name="icon-wrong"></uui-icon>
                        </uui-button>
                      `
                    : nothing}
                </uui-input>
              </div>

              <div class="status-filter">
                <uui-select
                  label=${localizeTerm(this, "merchelloCommon_status", "Status")}
                  .options=${[
                    { name: localizeTerm(this, "merchelloWarehouses_waitlistStatusActive", "Active"), value: "Active", selected: this._statusFilter === "Active" },
                    { name: localizeTerm(this, "merchelloWarehouses_waitlistStatusNotified", "Notified"), value: "Notified", selected: this._statusFilter === "Notified" },
                    { name: localizeTerm(this, "merchelloWarehouses_waitlistStatusUnsubscribed", "Unsubscribed"), value: "Unsubscribed", selected: this._statusFilter === "Unsubscribed" },
                    { name: localizeTerm(this, "merchelloWarehouses_waitlistStatusExpired", "Expired"), value: "Expired", selected: this._statusFilter === "Expired" },
                    { name: localizeTerm(this, "merchelloWarehouses_waitlistStatusAll", "All statuses"), value: "all", selected: this._statusFilter === "all" },
                  ]}
                  @change=${this._handleStatusChange}
                ></uui-select>
              </div>

              <div class="header-actions">
                ${canWrite
                  ? html`
                      <uui-button
                        look="primary"
                        color="positive"
                        .state=${this._isProcessing ? "waiting" : undefined}
                        label=${localizeTerm(this, "merchelloWarehouses_waitlistProcessNow", "Process Restock Alerts")}
                        ?disabled=${this._isProcessing || this._summary?.isEnabled === false || this._isAllStores}
                        @click=${() => void this._handleProcessNow()}>
                        ${this._isProcessing
                          ? localizeTerm(this, "merchelloWarehouses_waitlistProcessing", "Processing...")
                          : localizeTerm(this, "merchelloWarehouses_waitlistProcessNow", "Process Restock Alerts")}
                      </uui-button>
                    `
                  : nothing}
              </div>
            </div>
          </div>

          ${this._error
            ? html`
                <div class="error-banner" role="alert">
                  <div class="error-content">
                    <uui-icon name="icon-alert"></uui-icon>
                    <span>${this._error}</span>
                  </div>
                  <uui-button
                    compact
                    look="secondary"
                    label=${localizeTerm(this, "merchelloCommon_retry", "Retry")}
                    @click=${() => void this._loadAll()}
                  >
                    ${localizeTerm(this, "merchelloCommon_retry", "Retry")}
                  </uui-button>
                </div>
              `
            : this._isLoading
              ? html`<div class="loading-row"><uui-loader></uui-loader></div>`
              : this._items.length === 0
                ? html`
                    <merchello-empty-state
                      icon="icon-bell"
                      headline=${this._hasActiveFilters
                        ? localizeTerm(this, "merchelloWarehouses_waitlistFilteredEmptyHeadline", "No matching waitlist subscriptions")
                        : localizeTerm(this, "merchelloWarehouses_waitlistEmptyHeadline", "No waitlist subscriptions")}
                      message=${this._hasActiveFilters
                        ? localizeTerm(
                            this,
                            "merchelloWarehouses_waitlistFilteredEmptyMessage",
                            "Try clearing or adjusting your status, product, or search filters.",
                          )
                        : localizeTerm(
                            this,
                            "merchelloWarehouses_waitlistEmptyMessage",
                            "When shoppers request restock alerts on out-of-stock products, their requests will appear here.",
                          )}>
                      ${this._hasActiveFilters
                        ? html`
                            <uui-button
                              slot="action"
                              look="secondary"
                              label=${localizeTerm(this, "merchelloCommon_clearFilters", "Clear filters")}
                              @click=${this._clearAllFilters}>
                              ${localizeTerm(this, "merchelloCommon_clearFilters", "Clear filters")}
                            </uui-button>
                          `
                        : nothing}
                    </merchello-empty-state>
                  `
                : html`
                    <div class="table-container">
                      <uui-table class="merchello-table">
                        <uui-table-head>
                          <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_product", "Product")}</uui-table-head-cell>
                          <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_email", "Email")}</uui-table-head-cell>
                          <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_status", "Status")}</uui-table-head-cell>
                          <uui-table-head-cell class="nowrap-col">${localizeTerm(this, "merchelloWarehouses_waitlistRequestedAt", "Requested")}</uui-table-head-cell>
                          <uui-table-head-cell class="nowrap-col">${localizeTerm(this, "merchelloWarehouses_waitlistNotifiedAt", "Notified")}</uui-table-head-cell>
                          ${canWrite
                            ? html`<uui-table-head-cell class="actions-col">${localizeTerm(this, "merchelloCommon_actions", "Actions")}</uui-table-head-cell>`
                            : nothing}
                        </uui-table-head>
                        ${this._items.map(
                          (item) => html`
                            <uui-table-row>
                              <uui-table-cell>
                                <a
                                  class="product-link"
                                  href=${item.variantName
                                    ? getVariantDetailHref(item.productRootId, item.productId)
                                    : getProductDetailHref(item.productRootId)}>
                                  <strong>${item.productName}</strong>
                                </a>
                                ${item.variantName ? html`<div class="muted">${item.variantName}</div>` : nothing}
                                ${item.sku ? html`<div class="muted"><code>${item.sku}</code></div>` : nothing}
                              </uui-table-cell>
                              <uui-table-cell>${item.email}</uui-table-cell>
                              <uui-table-cell>
                                <span class="badge ${item.statusCssClass}">
                                  ${localizeStatusLabel(this, item.statusLabel, item.statusCssClass)}
                                </span>
                                ${item.notificationAttempts > 0
                                  ? html`
                                      <div class="muted">
                                        ${localizeTerm(
                                          this,
                                          "merchelloWarehouses_waitlistAttempts",
                                          "%0% attempt(s)",
                                          item.notificationAttempts,
                                        )}
                                      </div>
                                    `
                                  : nothing}
                                ${item.lastError
                                  ? html`<div class="delivery-error" title=${item.lastError}>${item.lastError}</div>`
                                  : nothing}
                              </uui-table-cell>
                              <uui-table-cell class="nowrap-col">${formatDateTime(item.dateCreatedUtc)}</uui-table-cell>
                              <uui-table-cell class="nowrap-col">${item.notifiedAtUtc ? formatDateTime(item.notifiedAtUtc) : "—"}</uui-table-cell>
                              ${canWrite
                                ? html`
                                    <uui-table-cell class="actions-col">
                                      <div class="actions-cell">
                                        <uui-button
                                          look="secondary"
                                          color="danger"
                                          compact
                                          label=${localizeTerm(this, "merchelloCommon_delete", "Delete")}
                                          ?disabled=${this._deletingId === item.id || this._isAllStores}
                                          @click=${() => void this._handleDelete(item)}>
                                          ${localizeTerm(this, "merchelloCommon_delete", "Delete")}
                                        </uui-button>
                                      </div>
                                    </uui-table-cell>
                                  `
                                : nothing}
                            </uui-table-row>
                          `,
                        )}
                      </uui-table>
                    </div>
                    ${pagination.totalItems > 0
                      ? html`
                          <merchello-pagination
                            .state=${pagination}
                            @page-change=${this._handlePageChange}
                          ></merchello-pagination>
                        `
                      : nothing}
                  `}
        </div>
      </umb-body-layout>
    `;
  }

  static override readonly styles = [
    collectionLayoutStyles,
    merchelloTableStyles,
    badgeStyles,
    css`
      .warnings-stack {
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-3);
      }

      .warning-banner {
        display: flex;
        align-items: center;
        gap: var(--uui-size-space-3);
        padding: var(--uui-size-space-3) var(--uui-size-space-4);
        border: 1px solid var(--merchello-color-warning-status-background, #8a6500);
        border-inline-start: 4px solid var(--merchello-color-warning-status-background, #8a6500);
        border-radius: var(--uui-border-radius);
        background: color-mix(in srgb, var(--uui-color-warning) 12%, var(--uui-color-surface));
        color: var(--uui-color-text);
      }

      .warning-banner uui-icon {
        color: var(--merchello-color-warning-status-background, #8a6500);
        flex-shrink: 0;
      }

      .info-banner {
        display: flex;
        align-items: center;
        gap: var(--uui-size-space-3);
        padding: var(--uui-size-space-3) var(--uui-size-space-4);
        border: 1px solid var(--uui-color-border);
        border-inline-start: 4px solid var(--uui-color-interactive);
        border-radius: var(--uui-border-radius);
        background: var(--uui-color-surface);
        color: var(--uui-color-text);
      }

      .info-banner uui-icon {
        color: var(--uui-color-interactive);
        flex-shrink: 0;
      }

      .warning-body {
        display: flex;
        flex-direction: column;
        gap: 2px;
        flex: 1 1 auto;
        font-size: var(--uui-type-small-size);
      }

      .kpi-grid {
        display: grid;
        grid-template-columns: repeat(auto-fit, minmax(200px, 1fr));
        gap: var(--uui-size-space-4);
      }

      .kpi-label {
        font-size: var(--uui-type-small-size);
        color: var(--uui-color-text-alt);
        margin-bottom: var(--uui-size-space-1);
      }

      .kpi-value {
        font-size: 1.75rem;
        font-weight: 700;
        color: var(--uui-color-text);
        font-variant-numeric: tabular-nums;
      }

      .top-products-list {
        display: flex;
        flex-wrap: wrap;
        gap: var(--uui-size-space-2);
        align-items: center;
      }

      .top-product-chip {
        display: inline-flex;
        align-items: center;
        gap: var(--uui-size-space-2);
        padding: 6px 12px;
        border-radius: 999px;
        border: 1px solid var(--uui-color-border);
        background: var(--uui-color-surface);
        color: var(--uui-color-text);
        cursor: pointer;
        font: inherit;
        font-size: var(--uui-type-small-size);
      }

      .top-product-chip:hover {
        border-color: var(--uui-color-interactive);
      }

      .top-product-chip:focus-visible {
        outline: 2px solid var(--uui-color-focus);
        outline-offset: 2px;
      }

      .top-product-chip.selected {
        border-color: var(--uui-color-selected);
        background: var(--uui-color-selected);
        color: var(--uui-color-selected-contrast);
      }

      .chip-count {
        font-weight: 700;
        padding: 1px 7px;
        border-radius: 999px;
        background: var(--uui-color-surface-alt);
        color: var(--uui-color-text);
      }

      .status-filter {
        min-width: 170px;
      }

      .status-filter uui-select {
        width: 100%;
      }

      .loading-row {
        display: flex;
        justify-content: center;
        padding: var(--uui-size-space-6);
      }

      .product-link {
        color: var(--uui-color-interactive);
        text-decoration: none;
      }

      .product-link:hover {
        text-decoration: underline;
      }

      .muted {
        font-size: var(--uui-type-small-size);
        color: var(--uui-color-text-alt);
      }

      .delivery-error {
        margin-top: 2px;
        font-size: var(--uui-type-small-size);
        color: var(--uui-color-danger);
        max-width: 280px;
        overflow: hidden;
        text-overflow: ellipsis;
        white-space: nowrap;
      }

      .error-banner {
        display: flex;
        align-items: center;
        justify-content: space-between;
        gap: var(--uui-size-space-3);
        padding: var(--uui-size-space-3);
        border-radius: var(--uui-border-radius);
        background: var(--uui-color-danger-standalone);
        color: var(--uui-color-danger-contrast);
      }

      .error-content {
        display: flex;
        align-items: center;
        gap: var(--uui-size-space-2);
      }
    `,
  ];
}

export default MerchelloBackInStockListElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-back-in-stock-list": MerchelloBackInStockListElement;
  }
}
