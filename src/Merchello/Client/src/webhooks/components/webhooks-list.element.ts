import { LitElement, html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import { UMB_MODAL_MANAGER_CONTEXT, UMB_CONFIRM_MODAL } from "@umbraco-cms/backoffice/modal";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import type { UmbModalManagerContext } from "@umbraco-cms/backoffice/modal";
import type {
  WebhookSubscriptionDto,
  WebhookSubscriptionQueryParams,
  WebhookTopicCategoryDto,
  WebhookStatsDto,
} from "@webhooks/types/webhooks.types.js";
import type { PaginationState, PageChangeEventDetail } from "@shared/types/pagination.types.js";
import { MerchelloApi } from "@api/merchello-api.js";
import { getStoreSettings } from "@api/store-settings.js";
import { MERCHELLO_STORE_CHANGED_EVENT } from "@stores/services/active-store.store.js";
import { formatRelativeDate, formatNumber } from "@shared/utils/formatting.js";
import { navigateToWebhookDetail } from "@shared/utils/navigation.js";
import { MERCHELLO_WEBHOOK_SUBSCRIPTION_MODAL } from "@webhooks/modals/webhook-subscription-modal.token.js";
import { MERCHELLO_WEBHOOK_TEST_MODAL } from "@webhooks/modals/webhook-test-modal.token.js";
import { MERCHELLO_WEBHOOK_INTEGRATION_GUIDE_MODAL } from "@webhooks/modals/webhook-integration-guide-modal.token.js";
import "@shared/components/pagination.element.js";
import "@shared/components/merchello-empty-state.element.js";
import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import { MerchelloPermissionsController } from "@permissions/controllers/permissions.controller.js";
import { collectionLayoutStyles } from "@shared/styles/collection-layout.styles.js";
import { merchelloTableStyles } from "@shared/styles/table.styles.js";
import { badgeStyles } from "@shared/styles/badge.styles.js";
import { localizeTerm } from "@localization/utils/localize.js";

type FilterTab = "all" | "active" | "inactive";

@customElement("merchello-webhooks-list")
export class MerchelloWebhooksListElement extends UmbElementMixin(LitElement) {
  @state() private _subscriptions: WebhookSubscriptionDto[] = [];
  @state() private _categories: WebhookTopicCategoryDto[] = [];
  @state() private _stats: WebhookStatsDto | null = null;
  @state() private _isLoading = true;
  @state() private _errorMessage: string | null = null;
  @state() private _page = 1;
  @state() private _pageSize = 50;
  @state() private _totalItems = 0;
  @state() private _totalPages = 0;
  @state() private _searchTerm = "";
  @state() private _activeTab: FilterTab = "all";

  private _searchDebounceTimer: ReturnType<typeof setTimeout> | null = null;
  #notificationContext?: UmbNotificationContext;
  #modalManager?: UmbModalManagerContext;
  #permissions = new MerchelloPermissionsController(this);
  #isConnected = false;
  #loadRequestId = 0;

  constructor() {
    super();
    this.consumeContext(UMB_NOTIFICATION_CONTEXT, (context) => {
      this.#notificationContext = context;
    });
    this.consumeContext(UMB_MODAL_MANAGER_CONTEXT, (context) => {
      this.#modalManager = context;
    });
  }

  #handleStoreChanged = (): void => {
    this._page = 1;
    void this._initializeAndLoad();
  };

  override connectedCallback(): void {
    super.connectedCallback();
    this.#isConnected = true;
    window.addEventListener(MERCHELLO_STORE_CHANGED_EVENT, this.#handleStoreChanged);
    this._initializeAndLoad();
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    this.#isConnected = false;
    window.removeEventListener(MERCHELLO_STORE_CHANGED_EVENT, this.#handleStoreChanged);
    this._clearSearchDebounceTimer();
  }

  private _clearSearchDebounceTimer(): void {
    if (this._searchDebounceTimer) {
      clearTimeout(this._searchDebounceTimer);
      this._searchDebounceTimer = null;
    }
  }

  private async _initializeAndLoad(): Promise<void> {
    const settings = await getStoreSettings();
    if (!this.#isConnected) return;
    this._pageSize = settings.defaultPaginationPageSize;

    // Load topics for create modal
    const { data: categories } = await MerchelloApi.getWebhookTopicsByCategory();
    if (!this.#isConnected) return;
    if (categories) {
      this._categories = categories;
    }

    // Load stats
    await this._refreshStats();

    this._loadSubscriptions();
  }

  private async _refreshStats(): Promise<void> {
    const { data: stats } = await MerchelloApi.getWebhookStats();
    if (!this.#isConnected) return;
    if (stats) {
      this._stats = stats;
    }
  }

  private async _loadSubscriptions(): Promise<void> {
    const requestId = ++this.#loadRequestId;
    this._isLoading = true;
    this._errorMessage = null;

    const params: WebhookSubscriptionQueryParams = {
      page: this._page,
      pageSize: this._pageSize,
    };

    if (this._searchTerm.trim()) {
      params.searchTerm = this._searchTerm.trim();
    }

    if (this._activeTab === "active") {
      params.isActive = true;
    } else if (this._activeTab === "inactive") {
      params.isActive = false;
    }

    const { data, error } = await MerchelloApi.getWebhookSubscriptions(params);

    if (!this.#isConnected || requestId !== this.#loadRequestId) return;

    if (error) {
      this._errorMessage = error.message;
      this._isLoading = false;
      return;
    }

    if (data) {
      this._subscriptions = data.items;
      this._totalItems = data.totalItems;
      this._totalPages = data.totalPages;
    }

    this._isLoading = false;
  }

  private _handleSearchInput(e: Event): void {
    const input = e.target as HTMLInputElement;
    const value = input.value;

    this._clearSearchDebounceTimer();

    this._searchDebounceTimer = setTimeout(() => {
      this._searchDebounceTimer = null;
      this._searchTerm = value;
      this._page = 1;
      void this._loadSubscriptions();
    }, 300);
  }

  private _handleSearchClear(): void {
    this._clearSearchDebounceTimer();
    this._searchTerm = "";
    this._page = 1;
    void this._loadSubscriptions();
  }

  private _handleTabChange(tab: FilterTab): void {
    this._activeTab = tab;
    this._page = 1;
    this._loadSubscriptions();
  }

  private _handlePageChange(e: CustomEvent<PageChangeEventDetail>): void {
    this._page = e.detail.page;
    this._loadSubscriptions();
  }

  private _getPaginationState(): PaginationState {
    return {
      page: this._page,
      pageSize: this._pageSize,
      totalItems: this._totalItems,
      totalPages: this._totalPages,
    };
  }

  private _handleOpenIntegrationGuide(): void {
    this.#modalManager?.open(this, MERCHELLO_WEBHOOK_INTEGRATION_GUIDE_MODAL, {
      data: { authType: "HMAC-SHA256" },
    });
  }

  private async _handleCreateSubscription(): Promise<void> {
    if (!this.#modalManager) return;

    const modal = this.#modalManager.open(this, MERCHELLO_WEBHOOK_SUBSCRIPTION_MODAL, {
      data: {
        subscription: undefined,
        topics: this._categories,
      },
    });

    const result = await modal.onSubmit().catch(() => modal.getValue());
    if (!this.#isConnected) return;
    if (result?.saved) {
      this._loadSubscriptions();
      await this._refreshStats();
    }
  }

  private async _handleEditSubscription(e: Event, subscription: WebhookSubscriptionDto): Promise<void> {
    e.preventDefault();
    e.stopPropagation();
    if (!this.#modalManager) return;

    // Fetch full details
    const { data: detail } = await MerchelloApi.getWebhookSubscription(subscription.id);
    if (!this.#isConnected || !detail) return;

    const modal = this.#modalManager.open(this, MERCHELLO_WEBHOOK_SUBSCRIPTION_MODAL, {
      data: {
        subscription: detail,
        topics: this._categories,
      },
    });

    const result = await modal.onSubmit().catch(() => modal.getValue());
    if (!this.#isConnected) return;
    if (result?.saved) {
      this._loadSubscriptions();
      await this._refreshStats();
    }
  }

  private async _handleTestSubscription(e: Event, subscription: WebhookSubscriptionDto): Promise<void> {
    e.preventDefault();
    e.stopPropagation();
    if (!this.#modalManager) return;

    const modal = this.#modalManager.open(this, MERCHELLO_WEBHOOK_TEST_MODAL, {
      data: { subscription },
    });

    const result = await modal.onSubmit().catch(() => modal.getValue());
    if (!this.#isConnected) return;
    if (result?.tested) {
      this._loadSubscriptions();
      await this._refreshStats();
    }
  }

  private async _handleToggleActive(e: Event, subscription: WebhookSubscriptionDto): Promise<void> {
    e.stopPropagation();

    // Optimistically update UI
    const initialIdx = this._subscriptions.findIndex((item) => item.id === subscription.id);
    if (initialIdx === -1) return;

    const previousState = this._subscriptions[initialIdx];
    const target = e.target as (EventTarget & { checked?: boolean }) | null;
    const nextIsActive =
      typeof target?.checked === "boolean" ? target.checked : !previousState.isActive;
    if (nextIsActive === previousState.isActive) return;

    this._subscriptions = [
      ...this._subscriptions.slice(0, initialIdx),
      { ...previousState, isActive: nextIsActive },
      ...this._subscriptions.slice(initialIdx + 1),
    ];

    const { data: updated, error } = await MerchelloApi.updateWebhookSubscription(subscription.id, {
      isActive: nextIsActive,
    });

    if (!this.#isConnected) return;

    const currentIdx = this._subscriptions.findIndex((item) => item.id === subscription.id);

    if (error) {
      // Revert only the affected row if still present
      if (currentIdx !== -1) {
        this._subscriptions = [
          ...this._subscriptions.slice(0, currentIdx),
          previousState,
          ...this._subscriptions.slice(currentIdx + 1),
        ];
      }
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(this, "merchelloStatus_failed", "Failed"),
          message: error.message,
        },
      });
      return;
    }

    if (updated && currentIdx !== -1) {
      this._subscriptions = [
        ...this._subscriptions.slice(0, currentIdx),
        updated,
        ...this._subscriptions.slice(currentIdx + 1),
      ];
    }

    await this._refreshStats();
    if (this._activeTab !== "all") {
      this._loadSubscriptions();
    }
  }

  private async _handleDeleteSubscription(e: Event, subscription: WebhookSubscriptionDto): Promise<void> {
    e.preventDefault();
    e.stopPropagation();

    if (!this.#modalManager) {
      this.#notificationContext?.peek("warning", {
        data: {
          headline: localizeTerm(
            this,
            "merchelloWebhooks_actionUnavailableHeadline",
            "Action unavailable",
          ),
          message: localizeTerm(
            this,
            "merchelloWebhooks_deleteConfirmUnavailable",
            "Delete confirmation is not available right now. Refresh and try again.",
          ),
        },
      });
      return;
    }

    const modalContext = this.#modalManager.open(this, UMB_CONFIRM_MODAL, {
      data: {
        headline: localizeTerm(
          this,
          "merchelloWebhooks_deleteWebhookHeadline",
          "Delete webhook",
        ),
        content: localizeTerm(
          this,
          "merchelloWebhooks_deleteWebhookContent",
          'Delete "%0%"? This action cannot be undone.',
          subscription.name,
        ),
        confirmLabel: localizeTerm(this, "merchelloCommon_delete", "Delete"),
        color: "danger",
      },
    });

    try {
      await modalContext.onSubmit();
    } catch {
      return;
    }
    if (!this.#isConnected) return;

    const { error } = await MerchelloApi.deleteWebhookSubscription(subscription.id);

    if (!this.#isConnected) return;

    if (error) {
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(this, "merchelloCommon_failedToDelete", "Failed to delete"),
          message: error.message,
        },
      });
      return;
    }

    this.#notificationContext?.peek("positive", {
      data: {
        headline: localizeTerm(this, "merchelloEmail_deletedHeadline", "Deleted"),
        message: localizeTerm(
          this,
          "merchelloWebhooks_webhookDeletedMessage",
          'Webhook "%0%" has been deleted.',
          subscription.name,
        ),
      },
    });
    this._loadSubscriptions();
    await this._refreshStats();
  }

  private _handleViewDeliveries(subscription: WebhookSubscriptionDto): void {
    navigateToWebhookDetail(subscription.id);
  }

  private static _isInteractiveTarget(target: EventTarget | null): boolean {
    return (
      target instanceof Element &&
      Boolean(target.closest("a, button, uui-button, uui-toggle, input, select, textarea"))
    );
  }

  private _handleRowKeydown(e: KeyboardEvent, subscription: WebhookSubscriptionDto): void {
    if (MerchelloWebhooksListElement._isInteractiveTarget(e.target)) {
      return;
    }
    if (e.key !== "Enter" && e.key !== " ") {
      return;
    }
    e.preventDefault();
    this._handleViewDeliveries(subscription);
  }

  private _renderCircuitBreakerAlert(): unknown {
    const autoDisabled = this._subscriptions.filter((sub) => sub.isAutoDisabled);
    if (autoDisabled.length === 0) return nothing;

    const message =
      autoDisabled.length === 1
        ? localizeTerm(
            this,
            "merchelloWebhooks_circuitBreakerBannerSingular",
            '1 webhook subscription ("%0%") was automatically paused after repeated delivery failures. Inspect its delivery log, resolve the endpoint error, and toggle it back to Active to resume delivery.',
            autoDisabled[0].name,
          )
        : localizeTerm(
            this,
            "merchelloWebhooks_circuitBreakerBannerPlural",
            "%0% webhook subscriptions were automatically paused after repeated delivery failures. Inspect their delivery logs, resolve endpoint errors, and re-enable each toggle to resume delivery.",
            autoDisabled.length,
          );

    return html`
      <div class="circuit-breaker-banner" role="alert">
        <uui-icon name="icon-alert"></uui-icon>
        <div class="circuit-breaker-body">
          <strong>
            ${localizeTerm(
              this,
              "merchelloWebhooks_circuitBreakerBannerHeadline",
              "Webhook circuit breaker triggered",
            )}
          </strong>
          <span>${message}</span>
        </div>
        ${this._activeTab !== "inactive"
          ? html`
              <uui-button
                look="secondary"
                compact
                label=${localizeTerm(
                  this,
                  "merchelloWebhooks_viewInactiveSubscriptions",
                  "View Inactive",
                )}
                @click=${() => this._handleTabChange("inactive")}>
                ${localizeTerm(
                  this,
                  "merchelloWebhooks_viewInactiveSubscriptions",
                  "View Inactive",
                )}
              </uui-button>
            `
          : nothing}
      </div>
    `;
  }

  private _renderStats(): unknown {
    if (!this._stats) return nothing;

    return html`
      <div class="stats-cards">
        <div class="stat-card">
          <div class="stat-value">${this._stats.totalSubscriptions}</div>
          <div class="stat-label">
            ${localizeTerm(
              this,
              "merchelloWebhooks_statTotalSubscriptions",
              "Total Subscriptions",
            )}
          </div>
        </div>
        <div class="stat-card">
          <div class="stat-value">${this._stats.activeSubscriptions}</div>
          <div class="stat-label">${localizeTerm(this, "merchelloCommon_active", "Active")}</div>
        </div>
        <div class="stat-card">
          <div class="stat-value">${formatNumber(this._stats.successRate, 1)}%</div>
          <div class="stat-label">
            ${localizeTerm(this, "merchelloWebhooks_statSuccessRate", "Success Rate")}
          </div>
        </div>
        <div class="stat-card">
          <div class="stat-value">
            ${localizeTerm(
              this,
              "merchelloWebhooks_msValue",
              "%0%ms",
              formatNumber(this._stats.averageResponseTimeMs, 0),
            )}
          </div>
          <div class="stat-label">
            ${localizeTerm(this, "merchelloWebhooks_statAvgResponse", "Avg Response")}
          </div>
        </div>
      </div>
    `;
  }

  private _renderLoadingState(): unknown {
    return html`<div class="loading"><uui-loader></uui-loader></div>`;
  }

  private _renderErrorState(): unknown {
    const retryLabel = localizeTerm(this, "merchelloCommon_retry", "Retry");
    return html`
      <uui-box
        class="error-box"
        headline=${localizeTerm(
          this,
          "merchelloWebhooks_couldNotLoadWebhooksHeadline",
          "Could not load webhooks",
        )}>
        <div class="error-content">
          <p>${this._errorMessage}</p>
          <uui-button look="secondary" label=${retryLabel} @click=${this._loadSubscriptions}>
            ${retryLabel}
          </uui-button>
        </div>
      </uui-box>
    `;
  }

  private _renderEmptyState(): unknown {
    if (this._searchTerm.trim() || this._activeTab !== "all") {
      return html`
        <merchello-empty-state
          icon="icon-search"
          headline=${localizeTerm(
            this,
            "merchelloWebhooks_noWebhooksFoundHeadline",
            "No webhooks found",
          )}
          message=${localizeTerm(
            this,
            "merchelloWebhooks_noWebhooksFoundMessage",
            "Try adjusting your search or filter.",
          )}>
        </merchello-empty-state>
      `;
    }

    return html`
      <merchello-empty-state
        icon="icon-link"
        headline=${localizeTerm(
          this,
          "merchelloWebhooks_noWebhooksConfiguredHeadline",
          "No webhooks configured",
        )}
        message=${localizeTerm(
          this,
          "merchelloWebhooks_noWebhooksConfiguredMessage",
          "Create your first webhook subscription to start receiving event notifications.",
        )}>
      </merchello-empty-state>
    `;
  }

  private _renderSearchAndFilters(): unknown {
    const integrationGuideLabel = localizeTerm(
      this,
      "merchelloWebhooks_integrationGuide",
      "Integration Guide",
    );
    const addWebhookLabel = localizeTerm(this, "merchelloWebhooks_addWebhook", "Add Webhook");
    const allLabel = localizeTerm(this, "merchelloCommon_all", "All");
    const activeLabel = localizeTerm(this, "merchelloCommon_active", "Active");
    const inactiveLabel = localizeTerm(this, "merchelloCommon_inactive", "Inactive");

    return html`
      <div class="filters">
        <div class="filters-top">
          <div class="search-box">
            <uui-input
              type="search"
              placeholder=${localizeTerm(
                this,
                "merchelloWebhooks_searchPlaceholder",
                "Search webhooks...",
              )}
              .value=${this._searchTerm}
              @input=${this._handleSearchInput}
              label=${localizeTerm(this, "merchelloWebhooks_searchLabel", "Search webhooks")}>
              <uui-icon name="icon-search" slot="prepend"></uui-icon>
              ${this._searchTerm
                ? html`
                    <uui-button
                      slot="append"
                      compact
                      look="secondary"
                      label=${localizeTerm(this, "merchelloEmail_clearSearch", "Clear search")}
                      @click=${this._handleSearchClear}>
                      <uui-icon name="icon-wrong"></uui-icon>
                    </uui-button>
                  `
                : nothing}
            </uui-input>
          </div>
          <div class="header-actions">
            <uui-button
              look="secondary"
              label=${integrationGuideLabel}
              @click=${this._handleOpenIntegrationGuide}>
              <uui-icon name="icon-book-alt"></uui-icon>
              ${integrationGuideLabel}
            </uui-button>
            ${this.#permissions.has(MERCHELLO_PERMISSIONS.settingsWrite)
              ? html`
                  <uui-button
                    look="primary"
                    color="positive"
                    label=${addWebhookLabel}
                    @click=${this._handleCreateSubscription}>
                    ${addWebhookLabel}
                  </uui-button>
                `
              : nothing}
          </div>
        </div>

        <uui-tab-group class="tabs">
          <uui-tab
            label=${allLabel}
            ?active=${this._activeTab === "all"}
            @click=${() => this._handleTabChange("all")}>
            ${allLabel}
          </uui-tab>
          <uui-tab
            label=${activeLabel}
            ?active=${this._activeTab === "active"}
            @click=${() => this._handleTabChange("active")}>
            ${activeLabel}
          </uui-tab>
          <uui-tab
            label=${inactiveLabel}
            ?active=${this._activeTab === "inactive"}
            @click=${() => this._handleTabChange("inactive")}>
            ${inactiveLabel}
          </uui-tab>
        </uui-tab-group>
      </div>
    `;
  }

  private _renderSubscriptionRow(subscription: WebhookSubscriptionDto, canWriteSettings: boolean): unknown {
    const activeStateLabel = subscription.isActive
      ? localizeTerm(this, "merchelloCommon_active", "Active")
      : localizeTerm(this, "merchelloCommon_inactive", "Inactive");

    return html`
      <uui-table-row
        class="clickable"
        tabindex="0"
        @click=${() => this._handleViewDeliveries(subscription)}
        @keydown=${(e: KeyboardEvent) => this._handleRowKeydown(e, subscription)}>
        <uui-table-cell>
          <div class="subscription-info">
            <span class="subscription-name">${subscription.name}</span>
            <span class="subscription-url">${subscription.targetUrl}</span>
          </div>
        </uui-table-cell>
        <uui-table-cell>
          <span class="topic-name">${subscription.topicDisplayName || subscription.topic}</span>
        </uui-table-cell>
        <uui-table-cell class="center">
          <div class="status-cell">
            <uui-toggle
              .checked=${subscription.isActive}
              ?disabled=${!canWriteSettings}
              @click=${(e: Event) => e.stopPropagation()}
              @change=${(e: Event) => {
                if (!canWriteSettings) return;
                void this._handleToggleActive(e, subscription);
              }}
              label=${localizeTerm(
                this,
                "merchelloWebhooks_toggleSubscriptionAria",
                "Toggle %0% (%1%)",
                subscription.name,
                activeStateLabel,
              )}>
              <uui-visually-hidden>${activeStateLabel}</uui-visually-hidden>
            </uui-toggle>
            ${subscription.isAutoDisabled
              ? html`
                  <span
                    class="badge badge-danger"
                    title=${subscription.autoDisabledReason ?? ""}>
                    ${localizeTerm(this, "merchelloWebhooks_autoDisabledBadge", "Auto-Disabled")}
                  </span>
                `
              : subscription.consecutiveFailures > 0
                ? html`
                    <span class="consecutive-warning">
                      ${localizeTerm(
                        this,
                        "merchelloWebhooks_consecutiveFailuresNote",
                        "%0% consecutive failure(s)",
                        subscription.consecutiveFailures,
                      )}
                    </span>
                  `
                : nothing}
          </div>
        </uui-table-cell>
        <uui-table-cell>
          ${subscription.lastTriggeredUtc
            ? formatRelativeDate(subscription.lastTriggeredUtc)
            : localizeTerm(this, "merchelloCommon_never", "Never")}
        </uui-table-cell>
        <uui-table-cell class="center">
          <div class="stats-inline">
            <span class="stat-success">${subscription.successCount}</span>
            <span class="stat-separator">/</span>
            <span class="stat-failure">${subscription.failureCount}</span>
          </div>
        </uui-table-cell>
        ${canWriteSettings
          ? html`
              <uui-table-cell class="actions-col">
                <div class="actions-cell">
                  <uui-button
                    look="secondary"
                    compact
                    label=${localizeTerm(
                      this,
                      "merchelloWebhooks_sendTestWebhookToAria",
                      "Send test webhook to %0%",
                      subscription.name,
                    )}
                    title=${localizeTerm(
                      this,
                      "merchelloWebhooks_sendTestWebhookTitle",
                      "Send test webhook",
                    )}
                    @click=${(e: Event) => this._handleTestSubscription(e, subscription)}>
                    <uui-icon name="icon-flash"></uui-icon>
                  </uui-button>
                  <uui-button
                    look="secondary"
                    compact
                    label=${localizeTerm(
                      this,
                      "merchelloWebhooks_editNamedAria",
                      "Edit %0%",
                      subscription.name,
                    )}
                    title=${localizeTerm(this, "merchelloCommon_edit", "Edit")}
                    @click=${(e: Event) => this._handleEditSubscription(e, subscription)}>
                    <uui-icon name="icon-edit"></uui-icon>
                  </uui-button>
                  <uui-button
                    look="secondary"
                    compact
                    color="danger"
                    label=${localizeTerm(
                      this,
                      "merchelloWebhooks_deleteNamedAria",
                      "Delete %0%",
                      subscription.name,
                    )}
                    title=${localizeTerm(this, "merchelloCommon_delete", "Delete")}
                    @click=${(e: Event) => this._handleDeleteSubscription(e, subscription)}>
                    <uui-icon name="icon-trash"></uui-icon>
                  </uui-button>
                </div>
              </uui-table-cell>
            `
          : nothing}
      </uui-table-row>
    `;
  }

  private _renderSubscriptionsTable(): unknown {
    const canWriteSettings = this.#permissions.has(MERCHELLO_PERMISSIONS.settingsWrite);

    return html`
      <div class="table-container">
        <uui-table class="merchello-table webhooks-table">
          <uui-table-head>
            <uui-table-head-cell>${localizeTerm(this, "merchelloWebhooks_colNameUrl", "Name / URL")}</uui-table-head-cell>
            <uui-table-head-cell>${localizeTerm(this, "merchelloWebhooks_colTopic", "Topic")}</uui-table-head-cell>
            <uui-table-head-cell class="center">${localizeTerm(this, "merchelloCommon_status", "Status")}</uui-table-head-cell>
            <uui-table-head-cell>${localizeTerm(this, "merchelloWebhooks_colLastTriggered", "Last Triggered")}</uui-table-head-cell>
            <uui-table-head-cell class="center">${localizeTerm(this, "merchelloWebhooks_colSuccessFail", "Success / Fail")}</uui-table-head-cell>
            ${canWriteSettings
              ? html`<uui-table-head-cell class="actions-col">${localizeTerm(
                  this,
                  "merchelloCommon_actions",
                  "Actions",
                )}</uui-table-head-cell>`
              : nothing}
          </uui-table-head>
          ${this._subscriptions.map((subscription) => this._renderSubscriptionRow(subscription, canWriteSettings))}
        </uui-table>
      </div>
    `;
  }

  private _renderContent(): unknown {
    if (this._isLoading) {
      return this._renderLoadingState();
    }
    if (this._errorMessage) {
      return this._renderErrorState();
    }
    if (this._subscriptions.length === 0) {
      return this._renderEmptyState();
    }
    return this._renderSubscriptionsTable();
  }

  override render() {
    return html`
      <umb-body-layout header-fit-height main-no-padding>
        <div class="webhooks-container layout-container">
          ${this._renderCircuitBreakerAlert()}
          ${this._renderStats()}
          ${this._renderSearchAndFilters()}
          ${this._renderContent()}

          ${this._subscriptions.length > 0 && !this._isLoading
            ? html`
                <merchello-pagination
                  .state=${this._getPaginationState()}
                  .disabled=${this._isLoading}
                  @page-change=${this._handlePageChange}>
                </merchello-pagination>
              `
            : nothing}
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
        height: 100%;
        background: var(--uui-color-background);
      }

      .stats-cards {
        display: grid;
        grid-template-columns: repeat(auto-fit, minmax(150px, 1fr));
        gap: var(--uui-size-space-4);
        margin: 0;
      }

      .circuit-breaker-banner {
        display: flex;
        align-items: center;
        gap: var(--uui-size-space-3);
        padding: var(--uui-size-space-3) var(--uui-size-space-4);
        border: 1px solid var(--uui-color-danger-standalone);
        border-inline-start-width: 4px;
        border-radius: var(--uui-border-radius);
        background: color-mix(in srgb, var(--uui-color-danger) 10%, var(--uui-color-surface));
        color: var(--uui-color-text);
        font-size: var(--uui-type-small-size);
      }

      .circuit-breaker-banner uui-icon {
        flex-shrink: 0;
        color: var(--uui-color-danger);
      }

      .circuit-breaker-body {
        display: flex;
        flex-direction: column;
        gap: 2px;
        flex: 1 1 auto;
      }

      .stat-card {
        background: var(--uui-color-surface);
        border: 1px solid var(--uui-color-border);
        border-radius: var(--uui-border-radius);
        padding: var(--uui-size-space-4);
        text-align: center;
      }

      .stat-value {
        font-size: var(--uui-type-h3-size);
        font-weight: 700;
        color: var(--uui-color-interactive);
      }

      .stat-label {
        font-size: var(--uui-type-small-size);
        color: var(--uui-color-text-alt);
        margin-top: var(--uui-size-space-1);
      }

      .search-box {
        max-width: 400px;
      }

      uui-table-head-cell,
      uui-table-cell {
        white-space: nowrap;
      }

      uui-table-head-cell.center,
      uui-table-cell.center {
        text-align: center;
      }

      .subscription-info {
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-1);
      }

      .subscription-name {
        font-weight: 500;
        color: var(--uui-color-interactive);
      }

      .subscription-url {
        font-size: var(--uui-type-small-size);
        color: var(--uui-color-text-alt);
        max-width: 300px;
        overflow: hidden;
        text-overflow: ellipsis;
      }

      .topic-name {
        font-weight: 500;
      }

      .status-cell {
        display: flex;
        flex-direction: column;
        align-items: center;
        gap: 4px;
      }

      .consecutive-warning {
        font-size: 0.72rem;
        color: var(--uui-color-danger);
      }

      .stats-inline {
        display: flex;
        gap: var(--uui-size-space-1);
        justify-content: center;
        font-size: var(--uui-type-small-size);
      }

      .stat-success {
        color: var(--uui-color-positive);
        font-weight: 500;
      }

      .stat-separator {
        color: var(--uui-color-text-alt);
      }

      .stat-failure {
        color: var(--uui-color-danger);
        font-weight: 500;
      }

      .loading {
        display: flex;
        justify-content: center;
        padding: var(--uui-size-space-6);
      }

      .error-box {
        margin-bottom: var(--uui-size-space-4);
      }

      .error-content {
        display: flex;
        flex-direction: column;
        align-items: flex-start;
        gap: var(--uui-size-space-3);
        color: var(--uui-color-danger);
      }

      .error-content p {
        margin: 0;
      }
    `,
  ];
}

export default MerchelloWebhooksListElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-webhooks-list": MerchelloWebhooksListElement;
  }
}

