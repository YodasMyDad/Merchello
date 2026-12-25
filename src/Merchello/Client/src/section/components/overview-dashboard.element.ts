import {
  LitElement,
  css,
  html,
  nothing,
  customElement,
  state,
} from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { UMB_MODAL_MANAGER_CONTEXT } from "@umbraco-cms/backoffice/modal";
import type { UmbModalManagerContext } from "@umbraco-cms/backoffice/modal";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import { MerchelloApi } from "@api/merchello-api.js";
import { applyStoreSettings, subscribeStoreSettings } from "@api/store-settings.js";
import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import {
  getCurrentUserPermissions,
  hasAnyPermission,
  hasPermission,
  subscribePermissions,
} from "@permissions/services/permissions.store.js";
import { formatCurrency, formatNumber, formatPercent } from "@shared/utils/formatting.js";
import {
  getChecklistTargetHref,
  getOrdersListHref,
  getOutstandingListHref,
  getProductsListHref,
  getStoresListHref,
  getStoreSettingsHref,
  getStoreSettingsMcpHref,
  navigateToOrderDetail,
} from "@shared/utils/navigation.js";
import { MerchelloActiveStoreController } from "@stores/controllers/active-store.controller.js";
import { ALL_STORES_TOKEN, MERCHELLO_STORE_CHANGED_EVENT } from "@stores/services/active-store.store.js";
import type { McpProposalListItemDto } from "@mcp/types/mcp.types.js";
import { MERCHELLO_MCP_OAUTH_CONSENT_MODAL } from "@mcp/modals/mcp-oauth-consent-modal.token.js";
import { MERCHELLO_MCP_PROPOSAL_REVIEW_MODAL } from "@mcp/modals/mcp-proposal-review-modal.token.js";
import { MERCHELLO_MCP_PROVIDER_HANDOFF_MODAL } from "@mcp/modals/mcp-provider-handoff-modal.token.js";
import type {
  DashboardStatsDto,
  OrderClickEventDetail,
  OrderColumnKey,
  OrderListItemDto,
  OrderStatsDto,
} from "@orders/types/order.types.js";
import type { StoreSetupStatusDto } from "@setup/types/setup.types.js";
import type { UpgradeStatusDto } from "@upgrade/types/upgrade.types.js";
import { localizeTerm } from "@localization/utils/localize.js";
import "@orders/components/order-table.element.js";
import "@setup/components/store-setup-wizard.element.js";
import "@upgrade/components/upgrade-assistant.element.js";

const handledOAuthAuthorizeIds = new Set<string>();

@customElement("merchello-overview-dashboard")
export class MerchelloOverviewDashboardElement extends UmbElementMixin(LitElement) {
  @state() private _setupStatus: StoreSetupStatusDto | null = null;
  @state() private _upgradeStatus: UpgradeStatusDto | null = null;
  @state() private _stats: DashboardStatsDto | null = null;
  @state() private _orderStats: OrderStatsDto | null = null;
  @state() private _recentOrders: OrderListItemDto[] = [];
  @state() private _isLoading = true;
  @state() private _loadError: string | null = null;
  @state() private _showWizardOverride = false;
  @state() private _showUpgradeOverride = false;
  @state() private _isUpdatingChecklist = false;
  @state() private _isUpdatingUpgradeBanner = false;
  @state() private _isInstallingStarterKit = false;
  @state() private _canReadOrders = false;
  @state() private _canReadStats = false;
  @state() private _canReadCatalog = false;
  @state() private _canReadSettings = false;
  @state() private _canWriteSettings = false;
  @state() private _pendingProposals: McpProposalListItemDto[] = [];
  @state() private _pendingProposalsTotal = 0;

  #modalManager?: UmbModalManagerContext;
  #notificationContext?: UmbNotificationContext;
  #pendingOAuthRequestId: string | null = null;
  #isConnected = false;
  #isApplyingOwnSettings = false;
  #unsubscribeSettings?: () => void;
  #unsubscribePermissions?: () => void;
  #storeController = new MerchelloActiveStoreController(this);
  #onStoreChanged = (): void => {
    if (!this.#isConnected) return;
    this._showWizardOverride = false;
    void this._loadAll();
  };

  constructor() {
    super();
    this.consumeContext(UMB_MODAL_MANAGER_CONTEXT, (context) => {
      this.#modalManager = context;
      if (this.#pendingOAuthRequestId && this.#modalManager) {
        const requestId = this.#pendingOAuthRequestId;
        this.#pendingOAuthRequestId = null;
        void this._openOAuthConsentModal(requestId);
      }
    });
    this.consumeContext(UMB_NOTIFICATION_CONTEXT, (context) => {
      this.#notificationContext = context;
    });
  }

  private get _recentOrderColumns(): OrderColumnKey[] {
    const isAllStores =
      this.#storeController.isMultiStore &&
      (this.#storeController.activeStoreId ?? "").toLowerCase() === ALL_STORES_TOKEN;
    return isAllStores
      ? ["invoiceNumber", "store", "customer", "date", "paymentStatus", "fulfillmentStatus", "total"]
      : ["invoiceNumber", "customer", "date", "paymentStatus", "fulfillmentStatus", "total"];
  }

  private get _isShowingWizard(): boolean {
    return this._showWizardOverride || Boolean(this._setupStatus && !this._setupStatus.setupCompleted);
  }

  override connectedCallback(): void {
    super.connectedCallback();
    this.#isConnected = true;
    window.addEventListener(MERCHELLO_STORE_CHANGED_EVENT, this.#onStoreChanged);
    this.#unsubscribeSettings = subscribeStoreSettings(() => {
      if (!this.#isApplyingOwnSettings && this._setupStatus && !this._isShowingWizard) {
        void this._refreshSetupStatusOnly();
      }
    });
    this.#unsubscribePermissions = subscribePermissions(() => {
      this._syncPermissions();
    });
    void this._loadAll();
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    this.#isConnected = false;
    window.removeEventListener(MERCHELLO_STORE_CHANGED_EVENT, this.#onStoreChanged);
    this.#unsubscribeSettings?.();
    this.#unsubscribeSettings = undefined;
    this.#unsubscribePermissions?.();
    this.#unsubscribePermissions = undefined;
  }

  private _syncPermissions(): void {
    this._canReadOrders = hasPermission(MERCHELLO_PERMISSIONS.ordersRead);
    this._canReadStats = hasAnyPermission([
      MERCHELLO_PERMISSIONS.ordersRead,
      MERCHELLO_PERMISSIONS.reportsRead,
    ]);
    this._canReadCatalog = hasPermission(MERCHELLO_PERMISSIONS.catalogRead);
    this._canReadSettings = hasPermission(MERCHELLO_PERMISSIONS.settingsRead);
    this._canWriteSettings = hasPermission(MERCHELLO_PERMISSIONS.settingsWrite);
  }

  private async _loadAll(): Promise<void> {
    this._isLoading = true;
    this._loadError = null;

    const [statusResult] = await Promise.all([
      MerchelloApi.getSetupStatus(),
      getCurrentUserPermissions(),
    ]);
    if (!this.#isConnected) return;
    this._syncPermissions();

    if (statusResult.error) {
      this._loadError =
        statusResult.error.message ||
        localizeTerm(this, "merchelloDashboard_failedToLoadOverview", "Failed to load store overview.");
    } else if (statusResult.data) {
      this._setupStatus = statusResult.data;
      this.#isApplyingOwnSettings = true;
      try {
        applyStoreSettings({
          currencyCode: statusResult.data.storeCurrencyCode,
          currencySymbol: statusResult.data.currencySymbol,
          defaultShippingCountry: statusResult.data.defaultShippingCountry,
          storeMode: statusResult.data.storeMode,
          isSimpleMode: statusResult.data.isSimpleMode,
          defaultWarehouseId: statusResult.data.defaultWarehouseId,
          setupCompleted: statusResult.data.setupCompleted,
        });
      } finally {
        this.#isApplyingOwnSettings = false;
      }

      const upgradePromise = this._canReadSettings
        ? MerchelloApi.getUpgradeStatus()
        : Promise.resolve({ data: undefined, error: undefined });

      const [upgradeResult] = await Promise.all([
        upgradePromise,
        statusResult.data.setupCompleted ? this._loadDashboardMetrics() : Promise.resolve(),
      ]);
      if (!this.#isConnected) return;

      if (upgradeResult.data) {
        this._upgradeStatus = upgradeResult.data;
      }
    }

    if (this.#isConnected) {
      this._isLoading = false;
      void this._loadPendingProposals();
      this._checkOAuthAuthorizeQueryParam();
    }
  }

  private _checkOAuthAuthorizeQueryParam(): void {
    const params = new URLSearchParams(window.location.search);
    const requestId = params.get("mcpAuthorize")?.trim();
    if (!requestId || handledOAuthAuthorizeIds.has(requestId)) return;

    handledOAuthAuthorizeIds.add(requestId);

    if (this.#modalManager) {
      void this._openOAuthConsentModal(requestId);
    } else {
      this.#pendingOAuthRequestId = requestId;
    }
  }

  private async _openOAuthConsentModal(requestId: string): Promise<void> {
    if (!this.#modalManager) return;
    await this.updateComplete;
    await new Promise((resolve) => setTimeout(resolve, 150));
    if (!this.#isConnected || !this.#modalManager) return;

    const modalContext = this.#modalManager.open(this, MERCHELLO_MCP_OAUTH_CONSENT_MODAL, {
      data: { requestId },
    });
    let redirected = false;
    try {
      const value = await modalContext?.onSubmit();
      redirected = Boolean(value?.redirectUrl);
    } catch {
      // Cancelled
    } finally {
      if (!redirected && this.#isConnected) {
        const params = new URLSearchParams(window.location.search);
        if (params.has("mcpAuthorize")) {
          params.delete("mcpAuthorize");
          const nextSearch = params.toString();
          const nextUrl = `${window.location.pathname}${nextSearch ? `?${nextSearch}` : ""}${window.location.hash}`;
          window.history.replaceState({}, "", nextUrl);
        }
      }
    }
  }

  private async _loadPendingProposals(): Promise<void> {
    const { data } = await MerchelloApi.getMcpProposals({ status: "Pending", page: 1, pageSize: 5 });
    if (!this.#isConnected) return;
    this._pendingProposals = data?.items ?? [];
    this._pendingProposalsTotal = data?.totalItems ?? this._pendingProposals.length;
  }

  private async _openPendingProposal(proposal: McpProposalListItemDto): Promise<void> {
    if (!this.#modalManager) return;
    const modalContext =
      proposal.mode === "ProviderSecretHandoff"
        ? this.#modalManager.open(this, MERCHELLO_MCP_PROVIDER_HANDOFF_MODAL, { data: { proposalId: proposal.id } })
        : this.#modalManager.open(this, MERCHELLO_MCP_PROPOSAL_REVIEW_MODAL, { data: { proposalId: proposal.id } });

    try {
      await modalContext?.onSubmit();
      if (this.#isConnected) {
        await this._loadPendingProposals();
        await this._refreshSetupStatusOnly();
      }
    } catch {
      // Cancelled
    }
  }

  private async _refreshSetupStatusOnly(): Promise<void> {
    const wasSetupCompleted = this._setupStatus?.setupCompleted ?? false;
    const statusResult = await MerchelloApi.getSetupStatus();
    if (!this.#isConnected || !statusResult.data) return;
    this._setupStatus = statusResult.data;
    if (!wasSetupCompleted && statusResult.data.setupCompleted) {
      await this._loadDashboardMetrics();
    }
  }

  private async _loadDashboardMetrics(): Promise<void> {
    const statsPromise = this._canReadStats
      ? MerchelloApi.getDashboardStats()
      : Promise.resolve({ data: undefined, error: undefined });
    const orderStatsPromise = this._canReadOrders
      ? MerchelloApi.getOrderStats()
      : Promise.resolve({ data: undefined, error: undefined });
    const ordersPromise = this._canReadOrders
      ? MerchelloApi.getOrders({ pageSize: 10, sortBy: "date", sortDir: "desc" })
      : Promise.resolve({ data: undefined, error: undefined });

    const [statsResult, orderStatsResult, ordersResult] = await Promise.all([
      statsPromise,
      orderStatsPromise,
      ordersPromise,
    ]);

    if (!this.#isConnected) return;

    if (statsResult.error || ordersResult.error) {
      this._loadError =
        statsResult.error?.message ||
        ordersResult.error?.message ||
        localizeTerm(
          this,
          "merchelloDashboard_someMetricsFailed",
          "Some dashboard metrics could not be loaded.",
        );
    }

    if (statsResult.data) {
      this._stats = statsResult.data;
    }

    if (orderStatsResult.data) {
      this._orderStats = orderStatsResult.data;
    }

    if (ordersResult.data) {
      this._recentOrders = ordersResult.data.items;
    }
  }

  private async _onSetupFinished(): Promise<void> {
    this._showWizardOverride = false;
    await this._loadAll();
  }

  private _onSetupCancelled(): void {
    this._showWizardOverride = false;
  }

  private async _onUpgradeFinished(): Promise<void> {
    this._showUpgradeOverride = false;
    await this._loadAll();
  }

  private _onUpgradeClosed(): void {
    this._showUpgradeOverride = false;
    void this._refreshUpgradeStatusOnly();
  }

  private async _refreshUpgradeStatusOnly(): Promise<void> {
    if (!this._canReadSettings) return;
    const { data } = await MerchelloApi.getUpgradeStatus();
    if (!this.#isConnected || !data) return;
    this._upgradeStatus = data;
  }

  private async _dismissUpgradeBanner(): Promise<void> {
    if (this._isUpdatingUpgradeBanner) return;
    this._isUpdatingUpgradeBanner = true;

    const { data, error } = await MerchelloApi.setUpgradeDismissed(true);
    if (!this.#isConnected) return;
    this._isUpdatingUpgradeBanner = false;

    if (!error && data) {
      this._upgradeStatus = data;
    }
  }

  private async _dismissChecklist(): Promise<void> {
    if (this._isUpdatingChecklist) return;
    this._isUpdatingChecklist = true;

    const { error } = await MerchelloApi.setGettingStartedDismissed(true);
    if (!this.#isConnected) return;
    this._isUpdatingChecklist = false;

    if (!error && this._setupStatus) {
      this._setupStatus = { ...this._setupStatus, gettingStartedDismissed: true };
    }
  }

  private async _handleInstallStarterKit(): Promise<void> {
    if (this._isInstallingStarterKit || !this._canWriteSettings) return;
    this._isInstallingStarterKit = true;

    const { data, error } = await MerchelloApi.installStarterKit();
    if (!this.#isConnected) return;
    this._isInstallingStarterKit = false;

    if (error || !data || !data.success) {
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(
            this,
            "merchelloDashboard_starterKitInstallFailedHeadline",
            "Starter storefront import failed",
          ),
          message:
            error?.message ||
            data?.message ||
            localizeTerm(
              this,
              "merchelloDashboard_starterKitInstallFailedFallback",
              "Could not install the starter storefront right now. You can also run Import from the uSync dashboard.",
            ),
        },
      });
      return;
    }

    this.#notificationContext?.peek("positive", {
      data: {
        headline: localizeTerm(
          this,
          "merchelloDashboard_starterKitInstalledHeadline",
          "Starter storefront is live",
        ),
        message: data.message,
      },
    });

    if (data.warning) {
      this.#notificationContext?.peek("warning", {
        data: {
          headline: localizeTerm(
            this,
            "merchelloDashboard_starterKitInstallWarningHeadline",
            "Starter storefront note",
          ),
          message: data.warning,
        },
      });
    }

    await this._refreshSetupStatusOnly();
  }

  private _getChangeClass(value: number): string {
    if (value > 0) return "positive";
    if (value < 0) return "negative";
    return "neutral";
  }

  private _renderUpgradeBannerCard() {
    const upgrade = this._upgradeStatus;
    if (!upgrade || !upgrade.shouldShowUpgradeBanner) {
      return nothing;
    }

    const blockerLabel =
      upgrade.blockerCount === 1
        ? localizeTerm(this, "merchelloDashboard_blockerCountSingular", "%0% blocker", upgrade.blockerCount)
        : localizeTerm(this, "merchelloDashboard_blockerCountPlural", "%0% blockers", upgrade.blockerCount);
    const warningLabel =
      upgrade.warningCount === 1
        ? localizeTerm(this, "merchelloDashboard_warningCountSingular", "%0% warning", upgrade.warningCount)
        : localizeTerm(this, "merchelloDashboard_warningCountPlural", "%0% warnings", upgrade.warningCount);
    const openUpgradeLabel = localizeTerm(
      this,
      "merchelloDashboard_openUpgradeAssistant",
      "Open Upgrade Assistant",
    );
    const readinessCopy =
      upgrade.autoFixableCount > 0
        ? localizeTerm(
            this,
            "merchelloDashboard_readinessChecksPassedAutoFix",
            "%0% of %1% v2 readiness checks passed (%2% can be fixed in 1 click inside the assistant).",
            upgrade.passedCount,
            upgrade.totalChecks,
            upgrade.autoFixableCount,
          )
        : localizeTerm(
            this,
            "merchelloDashboard_readinessChecksPassed",
            "%0% of %1% v2 readiness checks passed.",
            upgrade.passedCount,
            upgrade.totalChecks,
          );
    const expirationPausedCopy = upgrade.legacyUnpaidInvoiceExpirationPaused
      ? `${localizeTerm(
          this,
          "merchelloDashboard_legacyExpirationPaused",
          "Automatic unpaid checkout invoice expiration is paused until you review pre-upgrade invoices.",
        )} `
      : "";

    return html`
      <uui-box class="upgrade-banner-box">
        <div slot="headline" class="checklist-header-left">
          <umb-icon name="icon-wrench"></umb-icon>
          <span>${localizeTerm(this, "merchelloDashboard_upgradeAssistantTitle", "Merchello v1 → v2 Upgrade Assistant")}</span>
          ${upgrade.blockerCount > 0
            ? html`<span class="upgrade-pill blocker">${blockerLabel}</span>`
            : nothing}
          ${upgrade.warningCount > 0
            ? html`<span class="upgrade-pill warning">${warningLabel}</span>`
            : nothing}
        </div>
        <div slot="header-actions" class="checklist-header-actions">
          <uui-button
            look="primary"
            compact
            label=${openUpgradeLabel}
            @click=${() => {
              this._showUpgradeOverride = true;
            }}>
            ${openUpgradeLabel}
          </uui-button>
          ${this._canWriteSettings && !upgrade.upgradeDismissed && !upgrade.isUpgradeStateUnreadable
            ? html`
                <uui-button
                  look="default"
                  compact
                  label=${localizeTerm(this, "merchelloDashboard_dismissUpgradeReminder", "Dismiss upgrade reminder")}
                  ?disabled=${this._isUpdatingUpgradeBanner}
                  @click=${this._dismissUpgradeBanner}>
                  ${localizeTerm(this, "merchelloDashboard_dismiss", "Dismiss")}
                </uui-button>
              `
            : nothing}
        </div>
        <p class="upgrade-banner-copy">
          ${upgrade.isUpgradeStateUnreadable
            ? localizeTerm(
                this,
                "merchelloUpgrade_statusUnreadableMessage",
                "Merchello could not read from the database whether this site was upgraded from v1. As a precaution, unpaid checkout invoices do not expire automatically for now. Nothing was changed or cancelled. Check the database, restart the site, and look at the log if this message stays.",
              )
            : `${expirationPausedCopy}${readinessCopy}`}
        </p>
      </uui-box>
    `;
  }

  private _renderPendingProposalsBannerCard() {
    if (this._pendingProposals.length === 0) {
      return nothing;
    }

    return html`
      <uui-box class="mcp-proposals-banner" data-testid="overview-pending-proposals-banner">
        <div slot="headline" class="checklist-header-left">
          <umb-icon name="icon-wand"></umb-icon>
          <span>${localizeTerm(this, "merchelloDashboard_pendingAiProposals", "Pending AI Proposals")}</span>
          <span class="mcp-warning-pill">
            ${localizeTerm(
              this,
              "merchelloDashboard_awaitingApproval",
              "%0% awaiting approval",
              formatNumber(this._pendingProposalsTotal, 0),
            )}
          </span>
        </div>
        <div slot="header-actions" class="checklist-header-actions">
          ${this._canReadSettings
            ? html`
                <uui-button
                  look="secondary"
                  compact
                  label=${localizeTerm(this, "merchelloDashboard_openAiMcpSettings", "Open AI and MCP settings")}
                  href=${getStoreSettingsMcpHref()}
                >
                  ${localizeTerm(this, "merchelloDashboard_aiMcpSettings", "AI & MCP Settings")}
                </uui-button>
              `
            : nothing}
        </div>
        <div class="pending-proposal-list">
          ${this._pendingProposals.map(
            (proposal) => html`
              <div class="pending-proposal-row">
                <div class="pending-proposal-info">
                  <strong>${proposal.title}</strong>
                  <span class="pending-proposal-summary">${proposal.summary}</span>
                </div>
                <uui-button
                  look="primary"
                  color="positive"
                  compact
                  label=${proposal.mode === "ProviderSecretHandoff"
                    ? localizeTerm(this, "merchelloDashboard_enterKeysAndSaveNamed", "Enter keys and save %0%", proposal.title)
                    : localizeTerm(this, "merchelloDashboard_reviewAndApplyNamed", "Review and apply %0%", proposal.title)}
                  @click=${() => void this._openPendingProposal(proposal)}>
                  ${proposal.mode === "ProviderSecretHandoff"
                    ? localizeTerm(this, "merchelloDashboard_enterKeysAndSave", "Enter Keys & Save")
                    : localizeTerm(this, "merchelloDashboard_reviewAndApply", "Review & Apply")}
                </uui-button>
              </div>
            `,
          )}
        </div>
      </uui-box>
    `;
  }

  private _renderGettingStartedCard() {
    const status = this._setupStatus;
    if (!status || status.gettingStartedDismissed || status.checklist.length === 0) {
      return nothing;
    }

    const completedCount = status.checklist.filter((item) => item.isCompleted).length;
    const totalCount = status.checklist.length;
    const allDone = completedCount === totalCount;

    return html`
      <uui-box>
        <div slot="headline" class="checklist-header-left">
          <umb-icon name="icon-flag"></umb-icon>
          <span>${localizeTerm(this, "merchelloDashboard_gettingStarted", "Getting Started")}</span>
          <uui-tag color=${allDone ? "positive" : "default"} look="secondary">
            ${localizeTerm(
              this,
              "merchelloDashboard_checklistProgress",
              "%0% of %1% complete",
              completedCount,
              totalCount,
            )}
          </uui-tag>
        </div>
        ${this._canWriteSettings
          ? html`
              <div slot="header-actions" class="checklist-header-actions">
                <uui-button
                  look="secondary"
                  compact
                  label=${localizeTerm(this, "merchelloDashboard_setupWithAiLabel", "Set up with Claude or ChatGPT")}
                  href=${getStoreSettingsMcpHref()}>
                  ${localizeTerm(this, "merchelloDashboard_setupWithAiButton", "Set up with Claude / ChatGPT")}
                </uui-button>
                <uui-button
                  look="secondary"
                  compact
                  label=${localizeTerm(this, "merchelloDashboard_rerunSetupWizard", "Re-run Setup Wizard")}
                  @click=${() => (this._showWizardOverride = true)}>
                  ${localizeTerm(this, "merchelloDashboard_setupWizard", "Setup Wizard")}
                </uui-button>
                <uui-button
                  look="default"
                  compact
                  label=${localizeTerm(this, "merchelloDashboard_dismissChecklist", "Dismiss getting started checklist")}
                  ?disabled=${this._isUpdatingChecklist}
                  @click=${this._dismissChecklist}>
                  ${localizeTerm(this, "merchelloDashboard_dismiss", "Dismiss")}
                </uui-button>
              </div>
            `
          : nothing}

        <div class="checklist-items">
          ${status.checklist.map(
            (item) => html`
              <div class="checklist-row ${item.isCompleted ? "completed" : ""}">
                <div class="checklist-status">
                  ${item.isCompleted
                    ? html`<span class="check-circle done"><uui-icon name="icon-check"></uui-icon></span>`
                    : html`<span class="check-circle pending"></span>`}
                </div>
                <div class="checklist-copy">
                  <div class="checklist-title">${item.title}</div>
                  <div class="checklist-description">${item.description}</div>
                </div>
                <div class="checklist-action">
                  ${item.actionTarget === "install-starter-kit"
                    ? html`
                        <uui-button
                          look="primary"
                          color="positive"
                          compact
                          label=${item.actionLabel}
                          .state=${this._isInstallingStarterKit ? "waiting" : undefined}
                          ?disabled=${this._isInstallingStarterKit || !this._canWriteSettings}
                          @click=${this._handleInstallStarterKit}>
                          ${this._isInstallingStarterKit
                            ? localizeTerm(this, "merchelloDashboard_installingStarterKit", "Installing...")
                            : item.actionLabel}
                        </uui-button>
                      `
                    : item.actionTarget === "storefront"
                      ? html`
                          <uui-button
                            look="secondary"
                            compact
                            label=${item.actionLabel}
                            href=${status.starterKit?.storefrontUrl || "/"}
                            target="_blank"
                            rel="noopener noreferrer">
                            ${item.actionLabel}
                          </uui-button>
                        `
                      : html`
                          <uui-button
                            look=${item.isCompleted ? "default" : "secondary"}
                            compact
                            label=${item.actionLabel}
                            href=${getChecklistTargetHref(item.actionTarget)}>
                            ${item.actionLabel}
                          </uui-button>
                        `}
                </div>
              </div>
            `,
          )}
        </div>
      </uui-box>
    `;
  }

  override render() {
    if (this._isLoading) {
      return html`
        <umb-body-layout header-fit-height main-no-padding>
          <div class="content">
            <div class="loading">
              <uui-loader></uui-loader>
            </div>
          </div>
        </umb-body-layout>
      `;
    }

    if (
      this._upgradeStatus &&
      this._canReadSettings &&
      ((this._upgradeStatus.shouldShowUpgradeWizard && this._canWriteSettings) || this._showUpgradeOverride)
    ) {
      return html`
        <merchello-upgrade-assistant
          ?allowClose=${this._showUpgradeOverride || !this._upgradeStatus.shouldShowUpgradeWizard}
          @upgrade-completed=${this._onUpgradeFinished}
          @upgrade-deferred=${this._onUpgradeFinished}
          @upgrade-closed=${this._onUpgradeClosed}>
        </merchello-upgrade-assistant>
      `;
    }

    const isMultiStore = this.#storeController.isMultiStore && this.#storeController.stores.length > 1;
    const isAllStores = isMultiStore && (this.#storeController.activeStoreId ?? "").toLowerCase() === ALL_STORES_TOKEN;
    const activeStore = this.#storeController.activeStore;

    if (
      !isAllStores &&
      this._setupStatus &&
      this._canWriteSettings &&
      (!this._setupStatus.setupCompleted || this._showWizardOverride)
    ) {
      return html`
        <merchello-store-setup-wizard
          .setupStatus=${this._setupStatus}
          ?allowCancel=${this._showWizardOverride}
          @setup-completed=${this._onSetupFinished}
          @setup-skipped=${this._onSetupFinished}
          @setup-cancelled=${this._onSetupCancelled}>
        </merchello-store-setup-wizard>
      `;
    }

    const status = this._setupStatus;
    const isSimple = status?.isSimpleMode ?? true;
    const currencyCode = this._stats?.storeCurrencyCode || status?.storeCurrencyCode;
    const currencySymbol = this._stats?.storeCurrencySymbol || status?.currencySymbol;
    const overviewHeading = isAllStores
      ? localizeTerm(this, "merchelloDashboard_allStoresOverview", "All Stores Overview")
      : (status?.storeName ||
          activeStore?.displayName ||
          localizeTerm(this, "merchelloDashboard_storeOverview", "Store Overview"));
    const manageStoresLabel = localizeTerm(this, "merchelloDashboard_manageStores", "Manage Stores");
    const storeSettingsLabel = localizeTerm(this, "merchello_storeSettings", "Store Settings");
    const manageProductsLabel = localizeTerm(this, "merchelloDashboard_manageProducts", "Manage Products");
    const retryLabel = localizeTerm(this, "merchelloCommon_retry", "Retry");
    const thisMonthLabel = localizeTerm(this, "merchelloDashboard_thisMonth", "This Month");
    const viewAllOrdersLabel = localizeTerm(this, "merchelloDashboard_viewAllOrders", "View all orders");

    const productChange = this._stats?.productCountChange ?? 0;
    const productChangeText =
      productChange !== 0
        ? localizeTerm(
            this,
            "merchelloDashboard_changeThisMonth",
            "%0% this month",
            `${productChange > 0 ? "+" : ""}${productChange}`,
          )
        : localizeTerm(this, "merchelloDashboard_noChange", "No change");

    const customerChange = this._stats?.customerCountChange ?? 0;
    const customerChangeText =
      customerChange > 0
        ? localizeTerm(
            this,
            "merchelloDashboard_newCustomersThisMonth",
            "%0% new this month",
            `+${customerChange}`,
          )
        : customerChange < 0
          ? localizeTerm(
              this,
              "merchelloDashboard_changeThisMonth",
              "%0% this month",
              String(customerChange),
            )
          : localizeTerm(this, "merchelloDashboard_noNewCustomers", "No new customers");

    return html`
      <umb-body-layout header-fit-height main-no-padding>
        <div class="content">
          <div class="overview-header">
            <div class="overview-title">
              <h2>${overviewHeading}</h2>
              ${isAllStores
                ? html`
                    <uui-tag color="default" look="secondary">
                      ${localizeTerm(
                        this,
                        "merchelloDashboard_storesAggregate",
                        "%0% stores · Aggregate",
                        this.#storeController.stores.length,
                      )}
                    </uui-tag>
                  `
                : html`
                    ${isMultiStore && activeStore
                      ? html`
                          <uui-tag color="default" look="secondary">
                            ${activeStore.storeKey} · ${activeStore.storeCurrencyCode}
                          </uui-tag>
                        `
                      : nothing}
                    <uui-tag color=${isSimple ? "positive" : "default"} look="secondary">
                      ${isSimple
                        ? localizeTerm(this, "merchelloDashboard_simpleMode", "Simple Mode")
                        : localizeTerm(this, "merchelloDashboard_enterpriseMode", "Enterprise Mode")}
                    </uui-tag>
                  `}
            </div>
            <div class="overview-actions">
              ${!isAllStores && status?.starterKit?.isInstalled && status.starterKit.storefrontUrl
                ? html`
                    <uui-button
                      look="secondary"
                      label=${localizeTerm(this, "merchelloDashboard_viewStorefront", "View Storefront")}
                      href=${status.starterKit.storefrontUrl}
                      target="_blank"
                      rel="noopener noreferrer">
                      ${localizeTerm(this, "merchelloDashboard_viewStorefront", "View Storefront")}
                    </uui-button>
                  `
                : nothing}
              ${isMultiStore && this._canReadSettings
                ? html`
                    <uui-button look="secondary" label=${manageStoresLabel} href=${getStoresListHref()}>
                      ${manageStoresLabel}
                    </uui-button>
                  `
                : nothing}
              ${this._canWriteSettings && status?.gettingStartedDismissed
                ? html`
                    <uui-button
                      look="secondary"
                      label=${localizeTerm(this, "merchelloDashboard_runSetupWizard", "Run Setup Wizard")}
                      @click=${() => {
                        this._showWizardOverride = true;
                      }}>
                      ${localizeTerm(this, "merchelloDashboard_setupWizard", "Setup Wizard")}
                    </uui-button>
                  `
                : nothing}
              ${this._canReadSettings &&
              (this._upgradeStatus?.isV1UpgradeDetected ||
                this._upgradeStatus?.shouldShowUpgradeBanner ||
                this._upgradeStatus?.shouldShowUpgradeWizard)
                ? html`
                    <uui-button
                      look="secondary"
                      label=${localizeTerm(
                        this,
                        "merchelloDashboard_openV1V2UpgradeAssistant",
                        "Open v1 to v2 Upgrade Assistant",
                      )}
                      @click=${() => {
                        this._showUpgradeOverride = true;
                      }}>
                      ${localizeTerm(this, "merchelloDashboard_upgradeAssistant", "Upgrade Assistant")}
                    </uui-button>
                  `
                : nothing}
              ${this._canReadSettings
                ? html`
                    <uui-button look="secondary" label=${storeSettingsLabel} href=${getStoreSettingsHref()}>
                      ${storeSettingsLabel}
                    </uui-button>
                  `
                : nothing}
              ${this._canReadCatalog
                ? html`
                    <uui-button look="primary" label=${manageProductsLabel} href=${getProductsListHref()}>
                      ${manageProductsLabel}
                    </uui-button>
                  `
                : nothing}
            </div>
          </div>

          ${this._loadError
            ? html`
                <div class="error-banner" role="alert">
                  <uui-icon name="icon-alert"></uui-icon>
                  <span>${this._loadError}</span>
                  <uui-button look="secondary" compact label=${retryLabel} @click=${() => void this._loadAll()}>
                    ${retryLabel}
                  </uui-button>
                </div>
              `
            : nothing}

          ${this._canReadSettings ? this._renderUpgradeBannerCard() : nothing}

          ${this._renderPendingProposalsBannerCard()}

          ${this._canReadOrders && this._orderStats
            ? html`
                <div
                  class="ops-triage-grid"
                  aria-label=${localizeTerm(this, "merchelloDashboard_dailyOpsTriage", "Daily operations triage")}
                >
                  <a class="ops-triage-card" href=${getOrdersListHref()}>
                    <span class="ops-triage-icon ops-triage-icon--orders"><uui-icon name="icon-receipt-dollar"></uui-icon></span>
                    <div class="ops-triage-body">
                      <span class="ops-triage-value">${formatNumber(this._orderStats.ordersToday)}</span>
                      <span class="ops-triage-label">${localizeTerm(this, "merchelloDashboard_ordersToday", "Orders Today")}</span>
                    </div>
                  </a>
                  <a class="ops-triage-card" href=${getOrdersListHref()}>
                    <span class="ops-triage-icon ops-triage-icon--fulfilled"><uui-icon name="icon-truck"></uui-icon></span>
                    <div class="ops-triage-body">
                      <span class="ops-triage-value">${formatNumber(this._orderStats.ordersFulfilledToday)}</span>
                      <span class="ops-triage-label">${localizeTerm(this, "merchelloDashboard_fulfilledToday", "Fulfilled Today")}</span>
                    </div>
                  </a>
                  <a class="ops-triage-card" href=${getOutstandingListHref({ accountCustomersOnly: false })}>
                    <span class="ops-triage-icon ops-triage-icon--outstanding"><uui-icon name="icon-timer"></uui-icon></span>
                    <div class="ops-triage-body">
                      <span class="ops-triage-value">
                        ${formatCurrency(
                          this._orderStats.totalOutstandingValue,
                          this._orderStats.currencyCode || currencyCode,
                          currencySymbol,
                        )}
                      </span>
                      <span class="ops-triage-label">
                        ${localizeTerm(this, "merchello_outstanding", "Outstanding")}${this._orderStats.outstandingInvoiceCount ? ` (${formatNumber(this._orderStats.outstandingInvoiceCount)})` : ""}
                        ${this._orderStats.overdueInvoiceCount
                          ? html` · <strong class="ops-overdue">${localizeTerm(
                              this,
                              "merchelloDashboard_overdueCount",
                              "%0% overdue",
                              formatNumber(this._orderStats.overdueInvoiceCount),
                            )}</strong>`
                          : nothing}
                      </span>
                    </div>
                  </a>
                  ${this._canReadCatalog
                    ? html`
                        <a class="ops-triage-card" href=${getProductsListHref()}>
                          <span class="ops-triage-icon ops-triage-icon--catalog"><uui-icon name="icon-box"></uui-icon></span>
                          <div class="ops-triage-body">
                            <span class="ops-triage-value">${formatNumber(this._stats?.productCount ?? 0)}</span>
                            <span class="ops-triage-label">${localizeTerm(this, "merchelloDashboard_catalogProducts", "Catalogue Products")}</span>
                          </div>
                        </a>
                      `
                    : nothing}
                </div>
              `
            : nothing}

          ${this._canReadSettings && this._recentOrders.length === 0 ? this._renderGettingStartedCard() : nothing}

          ${this._canReadStats
            ? html`
                <div class="stats-grid">
                  <uui-box headline=${localizeTerm(this, "merchello_orders", "Orders")}>
                    <div class="stat-value">${formatNumber(this._stats?.ordersThisMonth ?? 0)}</div>
                    <div class="stat-label">${thisMonthLabel}</div>
                    <div class="stat-change ${this._getChangeClass(this._stats?.ordersChangePercent ?? 0)}">
                      ${localizeTerm(
                        this,
                        "merchelloDashboard_fromLastMonth",
                        "%0% from last month",
                        formatPercent(this._stats?.ordersChangePercent ?? 0),
                      )}
                    </div>
                  </uui-box>

                  <uui-box headline=${localizeTerm(this, "merchelloDashboard_revenue", "Revenue")}>
                    <div class="stat-value">
                      ${formatCurrency(this._stats?.revenueThisMonth ?? 0, currencyCode, currencySymbol)}
                    </div>
                    <div class="stat-label">${thisMonthLabel}</div>
                    <div class="stat-change ${this._getChangeClass(this._stats?.revenueChangePercent ?? 0)}">
                      ${localizeTerm(
                        this,
                        "merchelloDashboard_fromLastMonth",
                        "%0% from last month",
                        formatPercent(this._stats?.revenueChangePercent ?? 0),
                      )}
                    </div>
                  </uui-box>

                  <uui-box headline=${localizeTerm(this, "merchello_products", "Products")}>
                    <div class="stat-value">${formatNumber(this._stats?.productCount ?? 0)}</div>
                    <div class="stat-label">${localizeTerm(this, "merchelloDashboard_productsInCatalog", "Products in Catalogue")}</div>
                    <div class="stat-change ${this._getChangeClass(productChange)}">
                      ${productChangeText}
                    </div>
                  </uui-box>

                  <uui-box headline=${localizeTerm(this, "merchello_customers", "Customers")}>
                    <div class="stat-value">${formatNumber(this._stats?.customerCount ?? 0)}</div>
                    <div class="stat-label">${localizeTerm(this, "merchelloDashboard_uniqueCustomers", "Unique Customers")}</div>
                    <div class="stat-change ${this._getChangeClass(customerChange)}">
                      ${customerChangeText}
                    </div>
                  </uui-box>
                </div>
              `
            : nothing}

          ${this._canReadOrders
            ? html`
                <uui-box headline=${localizeTerm(this, "merchelloDashboard_recentOrders", "Recent Orders")}>
                  <uui-button slot="header-actions" look="secondary" compact label=${viewAllOrdersLabel} href=${getOrdersListHref()}>
                    ${viewAllOrdersLabel}
                  </uui-button>
                  ${this._recentOrders.length === 0
                    ? html`<p class="no-data">${localizeTerm(
                        this,
                        "merchelloDashboard_noOrdersYet",
                        "No orders yet. Once customers check out, recent orders will appear here.",
                      )}</p>`
                    : html`
                        <merchello-order-table
                          .orders=${this._recentOrders}
                          .columns=${this._recentOrderColumns}
                          @order-click=${(e: CustomEvent<OrderClickEventDetail>) =>
                            navigateToOrderDetail(e.detail.orderId)}>
                        </merchello-order-table>
                      `}
                </uui-box>
              `
            : nothing}

          ${this._canReadSettings && this._recentOrders.length > 0 ? this._renderGettingStartedCard() : nothing}
        </div>
      </umb-body-layout>
    `;
  }

  static override readonly styles = css`
    :host {
      display: block;
      height: 100%;
    }

    .content {
      padding: var(--uui-size-layout-1);
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-layout-1);
    }

    .loading {
      display: flex;
      justify-content: center;
      align-items: center;
      min-height: 280px;
    }

    .error-banner {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-3);
      padding: var(--uui-size-space-3) var(--uui-size-space-4);
      background: var(--uui-color-danger-standalone);
      color: var(--uui-color-danger-contrast);
      border-radius: var(--uui-border-radius);
    }

    .error-banner span {
      flex: 1;
    }

    .overview-header {
      display: flex;
      align-items: center;
      justify-content: space-between;
      gap: var(--uui-size-space-4);
      flex-wrap: wrap;
    }

    .overview-title {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-3);
      flex-wrap: wrap;
    }

    .overview-title h2 {
      margin: 0;
      font-size: var(--uui-type-h3-size);
      font-weight: 700;
      color: var(--uui-color-text);
    }

    .overview-actions {
      display: flex;
      gap: var(--uui-size-space-2);
      flex-wrap: wrap;
    }

    .ops-triage-grid {
      display: grid;
      grid-template-columns: repeat(auto-fit, minmax(210px, 1fr));
      gap: var(--uui-size-space-4);
    }

    .ops-triage-card {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-3);
      padding: var(--uui-size-space-4);
      background: var(--uui-color-surface);
      border: 1px solid var(--uui-color-border);
      border-radius: var(--uui-border-radius);
      text-decoration: none;
      color: var(--uui-color-text);
      transition: border-color 120ms ease, box-shadow 120ms ease;
    }

    .ops-triage-card:hover {
      border-color: var(--uui-color-interactive);
      box-shadow: var(--uui-shadow-depth-1);
    }

    .mcp-warning-pill {
      display: inline-flex;
      align-items: center;
      padding: 2px 10px;
      border-radius: 999px;
      font-size: var(--uui-type-small-size);
      font-weight: 600;
      background: var(--merchello-color-warning-status-background, #8a6500);
      color: #fff;
    }

    .pending-proposal-list {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-2);
    }

    .pending-proposal-row {
      display: flex;
      align-items: center;
      justify-content: space-between;
      gap: var(--uui-size-space-3);
      flex-wrap: wrap;
      padding: var(--uui-size-space-2) var(--uui-size-space-3);
      border: 1px solid var(--uui-color-border);
      border-radius: var(--uui-border-radius);
      background: var(--uui-color-surface-alt);
    }

    .pending-proposal-info {
      display: flex;
      flex-direction: column;
      gap: 2px;
      flex: 1;
      min-width: 220px;
    }

    .pending-proposal-summary {
      font-size: var(--uui-type-small-size);
      color: var(--uui-color-text-alt);
    }

    .ops-triage-card:focus-visible {
      outline: 2px solid var(--uui-color-interactive);
      outline-offset: 2px;
    }

    .ops-triage-icon {
      display: inline-flex;
      align-items: center;
      justify-content: center;
      width: 40px;
      height: 40px;
      border-radius: var(--uui-border-radius);
      font-size: 1.25rem;
      flex-shrink: 0;
    }

    .ops-triage-icon--orders {
      background: color-mix(in srgb, var(--uui-color-interactive) 12%, var(--uui-color-surface));
      color: var(--uui-color-interactive);
    }

    .ops-triage-icon--fulfilled {
      background: color-mix(in srgb, var(--uui-color-positive) 12%, var(--uui-color-surface));
      color: var(--uui-color-positive);
    }

    .ops-triage-icon--outstanding {
      background: color-mix(in srgb, var(--merchello-color-warning-status-background, #8a6500) 14%, var(--uui-color-surface));
      color: var(--merchello-color-warning-status-background, #8a6500);
    }

    .ops-triage-icon--catalog {
      background: var(--uui-color-surface-alt);
      color: var(--uui-color-text-alt);
    }

    .ops-triage-body {
      display: flex;
      flex-direction: column;
      gap: 2px;
      min-width: 0;
    }

    .ops-triage-value {
      font-size: 1.25rem;
      font-weight: 700;
      line-height: 1.2;
      font-variant-numeric: tabular-nums;
    }

    .ops-triage-label {
      font-size: 0.8125rem;
      color: var(--uui-color-text-alt);
    }

    .ops-overdue {
      color: var(--uui-color-danger);
    }

    .checklist-header {
      display: flex;
      align-items: center;
      justify-content: space-between;
      width: 100%;
      gap: var(--uui-size-space-3);
      flex-wrap: wrap;
    }

    .checklist-header-left {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
    }

    .checklist-header-actions {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
    }

    .checklist-items {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-2);
    }

    .checklist-row {
      display: grid;
      grid-template-columns: auto 1fr auto;
      gap: var(--uui-size-space-3);
      align-items: center;
      padding: var(--uui-size-space-3);
      border: 1px solid var(--uui-color-border);
      border-radius: var(--uui-border-radius);
      background: var(--uui-color-surface);
    }

    .checklist-row.completed {
      background: var(--uui-color-surface-alt);
    }

    .check-circle {
      width: 22px;
      height: 22px;
      border-radius: 50%;
      display: inline-flex;
      align-items: center;
      justify-content: center;
      box-sizing: border-box;
    }

    .check-circle.done {
      background: var(--uui-color-positive);
      color: var(--uui-color-positive-contrast);
      font-size: 0.75rem;
    }

    .check-circle.pending {
      border: 2px solid var(--uui-color-border-emphasis);
    }

    .checklist-title {
      font-weight: 600;
      color: var(--uui-color-text);
    }

    .checklist-row.completed .checklist-title {
      color: var(--uui-color-text-alt);
    }

    .checklist-description {
      font-size: var(--uui-type-small-size);
      color: var(--uui-color-text-alt);
      margin-top: 2px;
    }

    .upgrade-banner-copy {
      margin: 0;
      color: var(--uui-color-text-alt);
      font-size: var(--uui-type-small-size);
    }

    .upgrade-pill {
      display: inline-flex;
      align-items: center;
      padding: 2px 8px;
      border-radius: 999px;
      font-size: 0.75rem;
      font-weight: 600;
    }

    .upgrade-pill.blocker {
      background: var(--uui-color-danger);
      color: var(--uui-color-danger-contrast);
    }

    .upgrade-pill.warning {
      background: var(--merchello-color-warning-status-background, #8a6500);
      color: #fff;
    }

    .stats-grid {
      display: grid;
      grid-template-columns: repeat(4, minmax(0, 1fr));
      gap: var(--uui-size-layout-1);
    }

    .stat-value {
      font-size: 2rem;
      font-weight: 700;
      color: var(--uui-color-text);
      margin-bottom: var(--uui-size-space-2);
    }

    .stat-label {
      font-size: var(--uui-type-small-size);
      color: var(--uui-color-text-alt);
      margin-bottom: var(--uui-size-space-2);
    }

    .stat-change {
      font-size: var(--uui-type-small-size);
    }

    .stat-change.positive {
      color: var(--uui-color-positive);
    }

    .stat-change.negative {
      color: var(--uui-color-danger);
    }

    .stat-change.neutral {
      color: var(--uui-color-text-alt);
    }

    .recent-orders-header {
      display: flex;
      align-items: center;
      justify-content: space-between;
      width: 100%;
      gap: var(--uui-size-space-3);
      flex-wrap: wrap;
    }

    .no-data {
      text-align: center;
      color: var(--uui-color-text-alt);
      padding: var(--uui-size-layout-2);
      margin: 0;
    }

    @media (max-width: 1024px) {
      .stats-grid {
        grid-template-columns: repeat(2, minmax(0, 1fr));
      }
    }

    @media (max-width: 640px) {
      .stats-grid {
        grid-template-columns: 1fr;
      }

      .checklist-row {
        grid-template-columns: auto 1fr;
      }

      .checklist-action {
        grid-column: 1 / -1;
      }
    }
  `;
}

export default MerchelloOverviewDashboardElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-overview-dashboard": MerchelloOverviewDashboardElement;
  }
}
