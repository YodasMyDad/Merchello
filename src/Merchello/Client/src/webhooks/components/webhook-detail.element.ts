import { LitElement, html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import { UMB_MODAL_MANAGER_CONTEXT, UMB_CONFIRM_MODAL } from "@umbraco-cms/backoffice/modal";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import type { UmbModalManagerContext } from "@umbraco-cms/backoffice/modal";
import type {
  WebhookSubscriptionDetailDto,
  OutboundDeliveryDto,
  OutboundDeliveryQueryParams,
} from "@webhooks/types/webhooks.types.js";
import { OutboundDeliveryStatus, WebhookAuthType } from "@webhooks/types/webhooks.types.js";
import type { PaginationState, PageChangeEventDetail } from "@shared/types/pagination.types.js";
import { MerchelloApi } from "@api/merchello-api.js";
import { getStoreSettings } from "@api/store-settings.js";
import { formatRelativeDate } from "@shared/utils/formatting.js";
import { navigateToWebhooksList } from "@shared/utils/navigation.js";
import { UMB_WORKSPACE_CONTEXT } from "@umbraco-cms/backoffice/workspace";
import type { MerchelloWebhooksWorkspaceContext } from "@webhooks/contexts/webhooks-workspace.context.js";
import { getStatusesForDeliveryTab, type DeliveryFilterTab } from "@webhooks/utils/delivery-filtering.js";
import { MERCHELLO_WEBHOOK_SUBSCRIPTION_MODAL } from "@webhooks/modals/webhook-subscription-modal.token.js";
import { MERCHELLO_WEBHOOK_TEST_MODAL } from "@webhooks/modals/webhook-test-modal.token.js";
import { MERCHELLO_DELIVERY_DETAIL_MODAL } from "@webhooks/modals/delivery-detail-modal.token.js";
import { MERCHELLO_WEBHOOK_INTEGRATION_GUIDE_MODAL } from "@webhooks/modals/webhook-integration-guide-modal.token.js";
import "@shared/components/pagination.element.js";
import "@shared/components/merchello-empty-state.element.js";
import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import { MerchelloPermissionsController } from "@permissions/controllers/permissions.controller.js";
import { localizeStatusLabel, localizeTerm } from "@localization/utils/localize.js";

@customElement("merchello-webhook-detail")
export class MerchelloWebhookDetailElement extends UmbElementMixin(LitElement) {
  @state() private _subscription: WebhookSubscriptionDetailDto | null = null;
  @state() private _deliveries: OutboundDeliveryDto[] = [];
  @state() private _isLoading = true;
  @state() private _isLoadingDeliveries = false;
  @state() private _errorMessage: string | null = null;
  @state() private _page = 1;
  @state() private _pageSize = 20;
  @state() private _totalItems = 0;
  @state() private _totalPages = 0;
  @state() private _activeTab: DeliveryFilterTab = "all";
  @state() private _showSecret = false;
  @state() private _revealedSecret: string | null = null;
  @state() private _isRegenerating = false;
  @state() private _isReEnabling = false;
  @state() private _workspaceIsLoading = false;
  @state() private _workspaceError: string | null = null;

  #workspaceContext?: MerchelloWebhooksWorkspaceContext;
  #notificationContext?: UmbNotificationContext;
  #modalManager?: UmbModalManagerContext;
  #permissions = new MerchelloPermissionsController(this);
  #isConnected = false;
  #loadDeliveriesRequestId = 0;

  constructor() {
    super();
    this.consumeContext(UMB_WORKSPACE_CONTEXT, (context) => {
      this.#workspaceContext = context as MerchelloWebhooksWorkspaceContext;
      if (!this.#workspaceContext) return;
      this.observe(this.#workspaceContext.subscription, (subscription) => {
        const previousId = this._subscription?.id;
        this._subscription = subscription ?? null;
        if (subscription?.id !== previousId) {
          this._revealedSecret = null;
          this._showSecret = false;
        }
        if (subscription) {
          this._loadDeliveries();
        } else {
          this._deliveries = [];
          this._totalItems = 0;
          this._totalPages = 0;
        }
      }, '_subscription');
      this.observe(this.#workspaceContext.isLoading, (isLoading) => {
        this._workspaceIsLoading = isLoading ?? false;
      }, "_workspaceIsLoading");
      this.observe(this.#workspaceContext.loadError, (error) => {
        this._workspaceError = error ?? null;
      }, "_workspaceError");
    });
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
    this._initializeSettings();
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    this.#isConnected = false;
  }

  private async _initializeSettings(): Promise<void> {
    try {
      const settings = await getStoreSettings();
      if (!this.#isConnected) return;
      this._pageSize = Math.min(settings.defaultPaginationPageSize, 20);
    } catch {
      if (!this.#isConnected) return;
      this._errorMessage = localizeTerm(
        this,
        "merchelloWebhooks_failedToLoadSettings",
        "Failed to load settings.",
      );
    } finally {
      if (!this.#isConnected) return;
      this._isLoading = false;
    }
  }

  private async _loadDeliveries(): Promise<void> {
    if (!this._subscription) return;

    const requestId = ++this.#loadDeliveriesRequestId;
    this._isLoadingDeliveries = true;
    this._errorMessage = null;

    const params: OutboundDeliveryQueryParams = {
      page: this._page,
      pageSize: this._pageSize,
    };
    const statuses = getStatusesForDeliveryTab(this._activeTab);
    if (statuses && statuses.length > 0) {
      params.statuses = statuses;
    }

    const { data, error } = await MerchelloApi.getWebhookDeliveries(this._subscription.id, params);

    if (!this.#isConnected || requestId !== this.#loadDeliveriesRequestId) return;

    if (error) {
      this._errorMessage = error.message;
      this._isLoadingDeliveries = false;
      return;
    }

    if (data) {
      this._deliveries = data.items;
      this._totalItems = data.totalItems;
      this._totalPages = data.totalPages;
    }

    this._isLoadingDeliveries = false;
  }

  private _handleTabChange(tab: DeliveryFilterTab): void {
    this._activeTab = tab;
    this._page = 1;
    this._loadDeliveries();
  }

  private _handlePageChange(e: CustomEvent<PageChangeEventDetail>): void {
    this._page = e.detail.page;
    this._loadDeliveries();
  }

  private _getPaginationState(): PaginationState {
    return {
      page: this._page,
      pageSize: this._pageSize,
      totalItems: this._totalItems,
      totalPages: this._totalPages,
    };
  }

  private _handleBack(): void {
    navigateToWebhooksList();
  }

  private async _handleEdit(): Promise<void> {
    if (!this.#modalManager || !this._subscription) return;

    // Load topics for the modal
    const { data: categories } = await MerchelloApi.getWebhookTopicsByCategory();
    if (!this.#isConnected) return;

    const modal = this.#modalManager.open(this, MERCHELLO_WEBHOOK_SUBSCRIPTION_MODAL, {
      data: {
        subscription: this._subscription,
        topics: categories ?? [],
      },
    });

    const result = await modal.onSubmit().catch(() => undefined);
    if (!this.#isConnected) return;
    if (result?.saved) {
      this.#workspaceContext?.reloadSubscription();
    }
  }

  private async _handleTest(): Promise<void> {
    if (!this.#modalManager || !this._subscription) return;

    const modal = this.#modalManager.open(this, MERCHELLO_WEBHOOK_TEST_MODAL, {
      data: { subscription: this._subscription },
    });

    const result = await modal.onSubmit().catch(() => modal.getValue());
    if (!this.#isConnected) return;
    if (result?.tested) {
      this.#workspaceContext?.reloadSubscription();
      this._loadDeliveries();
    }
  }

  private _handleIntegrationGuide(): void {
    if (!this.#modalManager || !this._subscription) return;

    this.#modalManager.open(this, MERCHELLO_WEBHOOK_INTEGRATION_GUIDE_MODAL, {
      data: { authType: this._subscription.authTypeDisplay },
    });
  }

  private async _handleReEnable(): Promise<void> {
    if (!this._subscription || this._isReEnabling) return;

    this._isReEnabling = true;
    const { error } = await MerchelloApi.updateWebhookSubscription(this._subscription.id, {
      isActive: true,
    });
    if (!this.#isConnected) return;
    this._isReEnabling = false;

    if (error) {
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(
            this,
            "merchelloWebhooks_reEnableFailedHeadline",
            "Failed to re-enable webhook",
          ),
          message: error.message,
        },
      });
      return;
    }

    this.#notificationContext?.peek("positive", {
      data: {
        headline: localizeTerm(this, "merchelloWebhooks_reEnabledHeadline", "Webhook re-enabled"),
        message: localizeTerm(
          this,
          "merchelloWebhooks_reEnabledMessage",
          '"%0%" has been re-enabled and its failure counter was reset.',
          this._subscription.name,
        ),
      },
    });
    this.#workspaceContext?.reloadSubscription();
  }

  private async _handleDelete(): Promise<void> {
    if (!this._subscription) return;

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
          this._subscription.name,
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

    const { error } = await MerchelloApi.deleteWebhookSubscription(this._subscription.id);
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
          this._subscription.name,
        ),
      },
    });
    this._handleBack();
  }

  private _toggleSecretVisibility(): void {
    const activeSecret = this._revealedSecret ?? this._subscription?.secret ?? "";
    if (!activeSecret) return;
    this._showSecret = !this._showSecret;
  }

  private async _copySecret(secret: string): Promise<void> {
    if (!secret) return;
    try {
      await navigator.clipboard.writeText(secret);
      this.#notificationContext?.peek("positive", {
        data: {
          headline: localizeTerm(this, "merchelloCommon_copied", "Copied"),
          message: localizeTerm(
            this,
            "merchelloWebhooks_hmacSecretCopied",
            "HMAC secret copied to clipboard.",
          ),
        },
      });
    } catch {
      this.#notificationContext?.peek("warning", {
        data: {
          headline: localizeTerm(this, "merchelloWebhooks_copyFailedHeadline", "Copy failed"),
          message: localizeTerm(
            this,
            "merchelloWebhooks_clipboardUnavailableBrowser",
            "Clipboard access is unavailable in this browser context.",
          ),
        },
      });
    }
  }

  private async _handleRegenerateSecret(): Promise<void> {
    if (this._isRegenerating || !this._subscription) return;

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
            "merchelloWebhooks_regenerateConfirmUnavailable",
            "Secret regeneration confirmation is not available right now. Refresh and try again.",
          ),
        },
      });
      return;
    }

    const modalContext = this.#modalManager.open(this, UMB_CONFIRM_MODAL, {
      data: {
        headline: localizeTerm(
          this,
          "merchelloWebhooks_regenerateSecretHeadline",
          "Regenerate secret",
        ),
        content: localizeTerm(
          this,
          "merchelloWebhooks_regenerateSecretContent",
          "Generate a new HMAC secret and invalidate the current one.",
        ),
        confirmLabel: localizeTerm(this, "merchelloWebhooks_regenerateButton", "Regenerate"),
        color: "warning",
      },
    });

    try {
      await modalContext.onSubmit();
    } catch {
      return;
    }
    if (!this.#isConnected || !this._subscription) return;

    this._isRegenerating = true;
    try {
      const { data, error } = await MerchelloApi.regenerateWebhookSecret(this._subscription.id);
      if (!this.#isConnected) return;

      if (error) {
        this.#notificationContext?.peek("danger", {
          data: {
            headline: localizeTerm(
              this,
              "merchelloWebhooks_regenerateFailedHeadline",
              "Regenerate failed",
            ),
            message: error.message,
          },
        });
        return;
      }

      if (data?.secret) {
        this._revealedSecret = data.secret;
        this._showSecret = true;
        this.#notificationContext?.peek("positive", {
          data: {
            headline: localizeTerm(
              this,
              "merchelloWebhooks_secretRegeneratedHeadline",
              "Secret regenerated",
            ),
            message: localizeTerm(
              this,
              "merchelloWebhooks_secretRegeneratedMessage",
              "Copy the new HMAC secret now. It will not be shown again.",
            ),
          },
        });
      }
    } finally {
      if (this.#isConnected) {
        this._isRegenerating = false;
      }
    }
  }

  private async _handleViewDelivery(delivery: OutboundDeliveryDto): Promise<void> {
    if (!this.#modalManager) return;

    const modal = this.#modalManager.open(this, MERCHELLO_DELIVERY_DETAIL_MODAL, {
      data: { deliveryId: delivery.id },
    });

    const result = await modal.onSubmit().catch(() => modal.getValue());
    if (!this.#isConnected) return;
    if (result?.retried) {
      this.#workspaceContext?.reloadSubscription();
      this._loadDeliveries();
    }
  }

  private async _handleRetryDelivery(e: Event, delivery: OutboundDeliveryDto): Promise<void> {
    e.stopPropagation();

    const { error } = await MerchelloApi.retryDelivery(delivery.id);
    if (!this.#isConnected) return;

    if (error) {
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(
            this,
            "merchelloWebhooks_failedToRetryHeadline",
            "Failed to retry",
          ),
          message: error.message,
        },
      });
      return;
    }

    this.#notificationContext?.peek("positive", {
      data: {
        headline: localizeTerm(
          this,
          "merchelloWebhooks_retryAttemptedHeadline",
          "Retry attempted",
        ),
        message: localizeTerm(
          this,
          "merchelloWebhooks_retryAttemptedMessage",
          "The delivery retry has been executed.",
        ),
      },
    });
    this.#workspaceContext?.reloadSubscription();
    this._loadDeliveries();
  }

  private _handleDeliveryRowKeydown(e: KeyboardEvent, delivery: OutboundDeliveryDto): void {
    if (e.key !== "Enter" && e.key !== " ") {
      return;
    }
    e.preventDefault();
    this._handleViewDelivery(delivery);
  }

  private _getActiveTabDisplayLabel(): string {
    switch (this._activeTab) {
      case "succeeded":
        return localizeTerm(this, "merchelloStatus_succeeded", "Succeeded");
      case "failed":
        return localizeTerm(this, "merchelloStatus_failed", "Failed");
      case "pending":
        return localizeTerm(this, "merchelloStatus_pending", "Pending");
      default:
        return localizeTerm(this, "merchelloCommon_all", "All");
    }
  }

  private _renderHeader(): unknown {
    if (!this._subscription) return nothing;
    const backLabel = localizeTerm(this, "merchelloCommon_back", "Back");
    const integrationGuideLabel = localizeTerm(
      this,
      "merchelloWebhooks_integrationGuide",
      "Integration Guide",
    );
    const testLabel = localizeTerm(this, "merchelloCommon_test", "Test");
    const editLabel = localizeTerm(this, "merchelloCommon_edit", "Edit");
    const deleteLabel = localizeTerm(this, "merchelloCommon_delete", "Delete");

    return html`
      <div class="header">
        <uui-button
          look="secondary"
          compact
          label=${backLabel}
          @click=${this._handleBack}>
          <uui-icon name="icon-arrow-left"></uui-icon>
          ${backLabel}
        </uui-button>

        <div class="header-info">
          <h1>${this._subscription.name}</h1>
          <span class="status-badge ${this._subscription.isActive ? 'active' : this._subscription.isAutoDisabled ? 'auto-disabled' : 'inactive'}">
            ${this._subscription.isActive
              ? localizeTerm(this, "merchelloCommon_active", "Active")
              : this._subscription.isAutoDisabled
                ? localizeTerm(this, "merchelloWebhooks_autoDisabledBadge", "Auto-Disabled")
                : localizeTerm(this, "merchelloCommon_inactive", "Inactive")}
          </span>
        </div>

        <div class="header-actions">
          <uui-button look="secondary" label=${integrationGuideLabel} @click=${this._handleIntegrationGuide}>
            <uui-icon name="icon-book-alt"></uui-icon>
            ${integrationGuideLabel}
          </uui-button>
          ${this.#permissions.has(MERCHELLO_PERMISSIONS.settingsWrite)
            ? html`
                <uui-button look="secondary" label=${testLabel} @click=${this._handleTest}>
                  <uui-icon name="icon-flash"></uui-icon>
                  ${testLabel}
                </uui-button>
                <uui-button look="secondary" label=${editLabel} @click=${this._handleEdit}>
                  <uui-icon name="icon-edit"></uui-icon>
                  ${editLabel}
                </uui-button>
                <uui-button look="secondary" color="danger" label=${deleteLabel} @click=${this._handleDelete}>
                  <uui-icon name="icon-trash"></uui-icon>
                  ${deleteLabel}
                </uui-button>
              `
            : nothing}
        </div>
      </div>
    `;
  }

  private _renderCircuitBreakerBanner(): unknown {
    if (!this._subscription?.isAutoDisabled) return nothing;
    const sub = this._subscription;
    const canWriteSettings = this.#permissions.has(MERCHELLO_PERMISSIONS.settingsWrite);
    const reEnableLabel = localizeTerm(
      this,
      "merchelloWebhooks_reEnableSubscription",
      "Re-enable Subscription",
    );

    return html`
      <uui-box
        class="circuit-breaker-banner"
        headline=${localizeTerm(
          this,
          "merchelloWebhooks_circuitBreakerBannerHeadline",
          "Endpoint Auto-Disabled (Circuit Breaker)",
        )}>
        <div class="circuit-breaker-body">
          <div class="circuit-breaker-text">
            ${sub.autoDisabledReason ? html`<p class="breaker-reason">${sub.autoDisabledReason}</p>` : nothing}
            ${sub.autoDisabledAtUtc
              ? html`
                  <p class="breaker-meta">
                    ${localizeTerm(
                      this,
                      "merchelloWebhooks_circuitBreakerBannerMeta",
                      "Paused %0% after %1% consecutive failures.",
                      formatRelativeDate(sub.autoDisabledAtUtc),
                      sub.consecutiveFailures,
                    )}
                  </p>
                `
              : nothing}
          </div>
          ${canWriteSettings
            ? html`
                <uui-button
                  look="primary"
                  color="positive"
                  ?disabled=${this._isReEnabling}
                  state=${this._isReEnabling ? "waiting" : undefined}
                  label=${reEnableLabel}
                  @click=${this._handleReEnable}>
                  <uui-icon name="icon-power"></uui-icon>
                  ${reEnableLabel}
                </uui-button>
              `
            : nothing}
        </div>
      </uui-box>
    `;
  }

  private _renderSubscriptionInfo(): unknown {
    if (!this._subscription) return nothing;

    const sub = this._subscription;

    return html`
      <div class="info-section">
        <uui-box
          headline=${localizeTerm(
            this,
            "merchelloWebhooks_subscriptionDetailsHeadline",
            "Subscription Details",
          )}>
          <div class="info-grid">
            <div class="info-item">
              <span class="info-label">${localizeTerm(this, "merchelloWebhooks_colTopic", "Topic")}</span>
              <span class="info-value">${sub.topicDisplayName || sub.topic}</span>
            </div>
            <div class="info-item">
              <span class="info-label">${localizeTerm(this, "merchelloWebhooks_targetUrlLabel", "Target URL")}</span>
              <span class="info-value url">${sub.targetUrl}</span>
            </div>
            <div class="info-item">
              <span class="info-label">${localizeTerm(this, "merchelloWebhooks_authenticationLabel", "Authentication")}</span>
              <span class="info-value">${sub.authTypeDisplay}</span>
            </div>
            <div class="info-item">
              <span class="info-label">${localizeTerm(this, "merchelloWebhooks_timeoutLabel", "Timeout")}</span>
              <span class="info-value">
                ${localizeTerm(
                  this,
                  "merchelloWebhooks_timeoutSecondsValue",
                  "%0% seconds",
                  sub.timeoutSeconds,
                )}
              </span>
            </div>
            <div class="info-item">
              <span class="info-label">${localizeTerm(this, "merchelloCommon_created", "Created")}</span>
              <span class="info-value">${formatRelativeDate(sub.dateCreated)}</span>
            </div>
            ${Object.keys(sub.headers ?? {}).length > 0
              ? html`
                  <div class="info-item">
                    <span class="info-label">${localizeTerm(this, "merchelloWebhooks_customHeadersLabel", "Custom Headers")}</span>
                    <span class="info-value">${Object.keys(sub.headers).join(", ")}</span>
                  </div>
                `
              : nothing}
            ${sub.authType === WebhookAuthType.HmacSha256 || sub.authType === WebhookAuthType.HmacSha512 || sub.secret
              ? (() => {
                  const activeSecret = this._revealedSecret ?? sub.secret ?? "";
                  const hasSecret = activeSecret.length > 0;
                  return html`
                    <div class="info-item secret-item">
                      <span class="info-label">${localizeTerm(this, "merchelloWebhooks_hmacSecretLabel", "HMAC Secret")}</span>
                      <div class="secret-value">
                        <code>${hasSecret && this._showSecret ? activeSecret : "••••••••••••••••"}</code>
                        <uui-button
                          look="secondary"
                          compact
                          label=${this._showSecret
                            ? localizeTerm(this, "merchelloWebhooks_hideLabel", "Hide")
                            : localizeTerm(this, "merchelloWebhooks_showLabel", "Show")}
                          ?disabled=${!hasSecret}
                          @click=${this._toggleSecretVisibility}>
                          <uui-icon name=${this._showSecret ? "icon-eye-slash" : "icon-eye"}></uui-icon>
                        </uui-button>
                        <uui-button
                          look="secondary"
                          compact
                          label=${localizeTerm(this, "merchelloCommon_copy", "Copy")}
                          ?disabled=${!hasSecret}
                          @click=${() => this._copySecret(activeSecret)}>
                          <uui-icon name="icon-documents"></uui-icon>
                        </uui-button>
                        ${this.#permissions.has(MERCHELLO_PERMISSIONS.settingsWrite)
                          ? html`
                              <uui-button
                                look="secondary"
                                compact
                                label=${localizeTerm(this, "merchelloWebhooks_regenerateButton", "Regenerate")}
                                ?disabled=${this._isRegenerating}
                                @click=${this._handleRegenerateSecret}>
                                <uui-icon name="icon-refresh"></uui-icon>
                              </uui-button>
                            `
                          : nothing}
                      </div>
                      ${!hasSecret
                        ? html`<span class="secret-hint">${localizeTerm(
                            this,
                            "merchelloWebhooks_secretHiddenHint",
                            "Hidden for security. Regenerate to issue and view a new signing secret.",
                          )}</span>`
                        : nothing}
                    </div>
                  `;
                })()
              : nothing}
          </div>
        </uui-box>

        <div class="stats-cards">
          <div class="stat-card">
            <div class="stat-value success">${sub.successCount}</div>
            <div class="stat-label">${localizeTerm(this, "merchelloWebhooks_statSuccessful", "Successful")}</div>
          </div>
          <div class="stat-card">
            <div class="stat-value failure">${sub.failureCount}</div>
            <div class="stat-label">${localizeTerm(this, "merchelloStatus_failed", "Failed")}</div>
          </div>
          <div class="stat-card">
            <div class="stat-value">
              ${sub.lastTriggeredUtc
                ? formatRelativeDate(sub.lastTriggeredUtc)
                : localizeTerm(this, "merchelloCommon_never", "Never")}
            </div>
            <div class="stat-label">${localizeTerm(this, "merchelloWebhooks_colLastTriggered", "Last Triggered")}</div>
          </div>
        </div>
      </div>
    `;
  }

  private _renderDeliveriesTable(): unknown {
    if (this._isLoadingDeliveries) {
      return html`<div class="loading"><uui-loader></uui-loader></div>`;
    }

    if (this._deliveries.length === 0) {
      return html`
        <merchello-empty-state
          icon="icon-inbox"
          headline=${localizeTerm(
            this,
            "merchelloWebhooks_noDeliveriesFoundHeadline",
            "No deliveries found",
          )}
          message=${this._activeTab === "all"
            ? localizeTerm(
                this,
                "merchelloWebhooks_notTriggeredYetMessage",
                "This webhook hasn't been triggered yet.",
              )
            : localizeTerm(
                this,
                "merchelloWebhooks_noFilteredDeliveriesMessage",
                "No %0% deliveries found.",
                this._getActiveTabDisplayLabel().toLowerCase(),
              )}>
        </merchello-empty-state>
      `;
    }

    return html`
      <div class="table-container">
        <uui-table class="deliveries-table">
          <uui-table-head>
            <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_date", "Date")}</uui-table-head-cell>
            <uui-table-head-cell class="center">${localizeTerm(this, "merchelloCommon_status", "Status")}</uui-table-head-cell>
            <uui-table-head-cell class="center">${localizeTerm(this, "merchelloWebhooks_colResponse", "Response")}</uui-table-head-cell>
            <uui-table-head-cell class="center">${localizeTerm(this, "merchelloWebhooks_colDuration", "Duration")}</uui-table-head-cell>
            <uui-table-head-cell class="center">${localizeTerm(this, "merchelloWebhooks_colAttempt", "Attempt")}</uui-table-head-cell>
            <uui-table-head-cell class="actions-header">${localizeTerm(this, "merchelloCommon_actions", "Actions")}</uui-table-head-cell>
          </uui-table-head>
          ${this._deliveries.map((delivery) => this._renderDeliveryRow(delivery))}
        </uui-table>
      </div>
    `;
  }

  private _renderDeliveryRow(delivery: OutboundDeliveryDto): unknown {
    const canRetry =
      delivery.status === OutboundDeliveryStatus.Failed ||
      delivery.status === OutboundDeliveryStatus.Abandoned ||
      delivery.status === OutboundDeliveryStatus.Retrying;

    return html`
      <uui-table-row
        class="clickable"
        tabindex="0"
        @click=${() => this._handleViewDelivery(delivery)}
        @keydown=${(e: KeyboardEvent) => this._handleDeliveryRowKeydown(e, delivery)}>
        <uui-table-cell>${formatRelativeDate(delivery.dateCreated)}</uui-table-cell>
        <uui-table-cell class="center">
          <span class="badge ${delivery.statusCssClass}">
            ${localizeStatusLabel(this, delivery.statusDisplay, delivery.statusCssClass)}
          </span>
        </uui-table-cell>
        <uui-table-cell class="center">
          ${delivery.responseStatusCode !== null
            ? html`<span class="status-code status-code-${Math.floor(delivery.responseStatusCode / 100)}">${delivery.responseStatusCode}</span>`
            : "-"}
        </uui-table-cell>
        <uui-table-cell class="center">
          ${localizeTerm(this, "merchelloWebhooks_msValue", "%0%ms", delivery.durationMs)}
        </uui-table-cell>
        <uui-table-cell class="center">#${delivery.attemptNumber}</uui-table-cell>
        <uui-table-cell>
          <div class="actions-cell">
            <uui-button
              look="secondary"
              compact
              label=${localizeTerm(this, "merchelloCommon_view", "View")}
              @click=${(e: Event) => {
                e.stopPropagation();
                this._handleViewDelivery(delivery);
              }}>
              <uui-icon name="icon-eye"></uui-icon>
            </uui-button>
            ${canRetry && this.#permissions.has(MERCHELLO_PERMISSIONS.settingsWrite)
              ? html`
                  <uui-button
                    look="secondary"
                    compact
                    label=${localizeTerm(this, "merchelloCommon_retry", "Retry")}
                    @click=${(e: Event) => this._handleRetryDelivery(e, delivery)}>
                    <uui-icon name="icon-refresh"></uui-icon>
                  </uui-button>
                `
              : nothing}
          </div>
        </uui-table-cell>
      </uui-table-row>
    `;
  }

  override render() {
    if (this._isLoading || this._workspaceIsLoading) {
      return html`<div class="loading"><uui-loader></uui-loader></div>`;
    }

    const backToWebhooksLabel = localizeTerm(
      this,
      "merchelloWebhooks_backToWebhooks",
      "Back to Webhooks",
    );

    if (this._workspaceError) {
      return html`
        <umb-body-layout header-fit-height main-no-padding>
          <div class="detail-container">
            <merchello-empty-state
              icon="icon-alert"
              headline=${localizeTerm(
                this,
                "merchelloWebhooks_unableToLoadWebhookHeadline",
                "Unable to load webhook",
              )}
              message=${this._workspaceError}>
              <uui-button slot="action" look="secondary" label=${backToWebhooksLabel} @click=${this._handleBack}>
                ${backToWebhooksLabel}
              </uui-button>
            </merchello-empty-state>
          </div>
        </umb-body-layout>
      `;
    }

    if (!this._subscription) {
      return html`
        <umb-body-layout header-fit-height main-no-padding>
          <div class="detail-container">
            <merchello-empty-state
              icon="icon-alert"
              headline=${localizeTerm(
                this,
                "merchelloWebhooks_webhookNotFoundHeadline",
                "Webhook not found",
              )}
              message=${localizeTerm(
                this,
                "merchelloWebhooks_webhookNotFoundMessage",
                "The requested webhook subscription could not be found.",
              )}>
              <uui-button slot="action" look="secondary" label=${backToWebhooksLabel} @click=${this._handleBack}>
                ${backToWebhooksLabel}
              </uui-button>
            </merchello-empty-state>
          </div>
        </umb-body-layout>
      `;
    }

    const retryLabel = localizeTerm(this, "merchelloCommon_retry", "Retry");
    const allLabel = localizeTerm(this, "merchelloCommon_all", "All");
    const succeededLabel = localizeTerm(this, "merchelloStatus_succeeded", "Succeeded");
    const failedLabel = localizeTerm(this, "merchelloStatus_failed", "Failed");
    const pendingLabel = localizeTerm(this, "merchelloStatus_pending", "Pending");

    return html`
      <umb-body-layout header-fit-height main-no-padding>
        <div class="detail-container">
          ${this._renderHeader()}
          ${this._renderCircuitBreakerBanner()}
          ${this._errorMessage
            ? html`
                <uui-box
                  class="error-box"
                  headline=${localizeTerm(
                    this,
                    "merchelloWebhooks_couldNotLoadDeliveryHistory",
                    "Could not load delivery history",
                  )}>
                  <div class="error-content">
                    <p>${this._errorMessage}</p>
                    <uui-button look="secondary" label=${retryLabel} @click=${this._loadDeliveries}>
                      ${retryLabel}
                    </uui-button>
                  </div>
                </uui-box>
              `
            : nothing}
          ${this._renderSubscriptionInfo()}

          <div class="deliveries-section">
            <h2>${localizeTerm(this, "merchelloWebhooks_deliveryHistoryHeadline", "Delivery History")}</h2>

            <uui-tab-group class="filter-tabs">
              <uui-tab
                label=${allLabel}
                ?active=${this._activeTab === "all"}
                @click=${() => this._handleTabChange("all")}>
                ${allLabel}
              </uui-tab>
              <uui-tab
                label=${succeededLabel}
                ?active=${this._activeTab === "succeeded"}
                @click=${() => this._handleTabChange("succeeded")}>
                ${succeededLabel}
              </uui-tab>
              <uui-tab
                label=${failedLabel}
                ?active=${this._activeTab === "failed"}
                @click=${() => this._handleTabChange("failed")}>
                ${failedLabel}
              </uui-tab>
              <uui-tab
                label=${pendingLabel}
                ?active=${this._activeTab === "pending"}
                @click=${() => this._handleTabChange("pending")}>
                ${pendingLabel}
              </uui-tab>
            </uui-tab-group>

            ${this._renderDeliveriesTable()}

            ${this._deliveries.length > 0 && !this._isLoadingDeliveries
              ? html`
                  <merchello-pagination
                    .state=${this._getPaginationState()}
                    .disabled=${this._isLoadingDeliveries}
                    @page-change=${this._handlePageChange}>
                  </merchello-pagination>
                `
              : nothing}
          </div>
        </div>
      </umb-body-layout>
    `;
  }

  static override readonly styles = [
    css`
      :host {
        display: block;
        height: 100%;
        background: var(--uui-color-background);
      }

      .detail-container {
        max-width: 100%;
        padding: var(--uui-size-layout-1);
      }

      .header {
        display: flex;
        align-items: center;
        gap: var(--uui-size-space-4);
        margin-bottom: var(--uui-size-space-5);
      }

      .header-info {
        flex: 1;
        display: flex;
        align-items: center;
        gap: var(--uui-size-space-3);
      }

      .header-info h1 {
        margin: 0;
        font-size: var(--uui-type-h4-size);
        font-weight: 700;
      }

      .header-actions {
        display: flex;
        gap: var(--uui-size-space-2);
        flex-wrap: wrap;
      }

      .header-actions uui-button uui-icon {
        margin-inline-end: var(--uui-size-space-1);
      }

      .status-badge {
        padding: var(--uui-size-space-1) var(--uui-size-space-2);
        border-radius: var(--uui-border-radius);
        font-size: var(--uui-type-small-size);
        font-weight: 600;
      }

      .status-badge.active {
        background: var(--uui-color-positive-standalone);
        color: var(--uui-color-positive-contrast);
      }

      .status-badge.inactive {
        background: var(--uui-color-default);
        color: var(--uui-color-text-alt);
      }

      .status-badge.auto-disabled {
        background: var(--uui-color-danger-standalone);
        color: var(--uui-color-danger-contrast);
      }

      .circuit-breaker-banner {
        margin-bottom: var(--uui-size-space-4);
        border-left: 4px solid var(--uui-color-danger-standalone);
      }

      .circuit-breaker-body {
        display: flex;
        flex-wrap: wrap;
        align-items: center;
        justify-content: space-between;
        gap: var(--uui-size-space-4);
      }

      .circuit-breaker-text {
        display: flex;
        flex-direction: column;
        gap: 4px;
      }

      .breaker-reason {
        margin: 0;
        font-weight: 500;
      }

      .breaker-meta {
        margin: 0;
        font-size: var(--uui-type-small-size);
        color: var(--uui-color-text-alt);
      }

      .info-section {
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-4);
        margin-bottom: var(--uui-size-space-5);
      }

      .info-grid {
        display: grid;
        grid-template-columns: repeat(auto-fill, minmax(250px, 1fr));
        gap: var(--uui-size-space-4);
      }

      .info-item {
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-1);
      }

      .info-label {
        font-size: var(--uui-type-small-size);
        color: var(--uui-color-text-alt);
        font-weight: 600;
      }

      .info-value {
        color: var(--uui-color-text);
      }

      .info-value.url {
        word-break: break-all;
        font-family: monospace;
        font-size: 0.875rem;
      }

      .secret-item {
        grid-column: 1 / -1;
      }

      .secret-value {
        display: flex;
        align-items: center;
        gap: var(--uui-size-space-2);
      }

      .secret-value code {
        background: var(--uui-color-surface-alt);
        padding: var(--uui-size-space-1) var(--uui-size-space-2);
        border-radius: var(--uui-border-radius);
        font-family: monospace;
        font-size: 0.875rem;
      }

      .secret-hint {
        font-size: var(--uui-type-small-size);
        color: var(--uui-color-text-alt);
      }

      .stats-cards {
        display: grid;
        grid-template-columns: repeat(auto-fit, minmax(150px, 1fr));
        gap: var(--uui-size-space-4);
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
      }

      .stat-value.success {
        color: var(--uui-color-positive);
      }

      .stat-value.failure {
        color: var(--uui-color-danger);
      }

      .stat-label {
        font-size: var(--uui-type-small-size);
        color: var(--uui-color-text-alt);
        margin-top: var(--uui-size-space-1);
      }

      .deliveries-section h2 {
        margin: 0 0 var(--uui-size-space-3) 0;
        font-size: var(--uui-type-h5-size);
        font-weight: 600;
      }

      .filter-tabs {
        margin-bottom: var(--uui-size-space-4);
      }

      .table-container {
        overflow-x: auto;
        background: var(--uui-color-surface);
        border: 1px solid var(--uui-color-border);
        border-radius: var(--uui-border-radius);
        margin-bottom: var(--uui-size-space-4);
      }

      .deliveries-table {
        width: 100%;
      }

      uui-table-head-cell,
      uui-table-cell {
        white-space: nowrap;
      }

      uui-table-head-cell.center,
      uui-table-cell.center {
        text-align: center;
      }

      uui-table-row.clickable {
        cursor: pointer;
      }

      uui-table-row.clickable:hover {
        background: var(--uui-color-surface-emphasis);
      }

      .badge {
        display: inline-block;
        padding: var(--uui-size-space-1) var(--uui-size-space-2);
        border-radius: var(--uui-border-radius);
        font-size: var(--uui-type-small-size);
        font-weight: 500;
      }

      .badge-positive {
        background: var(--uui-color-positive-standalone);
        color: var(--uui-color-positive-contrast);
      }

      .badge-danger {
        background: var(--uui-color-danger-standalone);
        color: var(--uui-color-danger-contrast);
      }

      .badge-warning {
        background: var(--merchello-color-warning-status-background, #8a6500);
        color: #fff;
      }

      .badge-default {
        background: var(--uui-color-text-alt);
        color: #fff;
      }

      .status-code {
        font-family: monospace;
        font-weight: 500;
      }

      .status-code-2 {
        color: var(--uui-color-positive);
      }

      .status-code-4,
      .status-code-5 {
        color: var(--uui-color-danger);
      }

      .actions-header {
        text-align: end;
      }

      .actions-cell {
        display: flex;
        gap: var(--uui-size-space-1);
        justify-content: flex-end;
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

      @media (max-width: 1000px) {
        .header {
          flex-wrap: wrap;
        }

        .header-actions {
          width: 100%;
          flex-wrap: wrap;
        }
      }
    `,
  ];
}

export default MerchelloWebhookDetailElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-webhook-detail": MerchelloWebhookDetailElement;
  }
}

