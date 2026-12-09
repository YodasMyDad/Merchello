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
  @state() private _canReadOrders = false;
  @state() private _canReadStats = false;
  @state() private _canReadCatalog = false;
  @state() private _canReadSettings = false;
  @state() private _canWriteSettings = false;
  @state() private _pendingProposals: McpProposalListItemDto[] = [];
  @state() private _pendingProposalsTotal = 0;

  #modalManager?: UmbModalManagerContext;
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
  }

  private get _recentOrderColumns(): OrderColumnKey[] {
    const isAllStores =
      this.#storeController.isMultiStore &&
      (this.#storeController.activeStoreId ?? "").toLowerCase() === ALL_STORES_TOKEN;
    return isAllStores
      ? ["invoiceNumber", "store", "customer", "date", "paymentStatus", "fulfillmentStatus", "total"]
      : ["invoiceNumber", "customer", "date", "paymentStatus", "fulfillmentStatus", "total"];
  }

  override connectedCallback(): void {
    super.connectedCallback();
    this.#isConnected = true;
    window.addEventListener(MERCHELLO_STORE_CHANGED_EVENT, this.#onStoreChanged);
    this.#unsubscribeSettings = subscribeStoreSettings(() => {
      if (!this.#isApplyingOwnSettings && this._setupStatus && !this._showWizardOverride) {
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
      this._loadError = statusResult.error.message || "Failed to load store overview.";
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
    const statusResult = await MerchelloApi.getSetupStatus();
    if (!this.#isConnected || !statusResult.data) return;
    this._setupStatus = statusResult.data;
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
        "Some dashboard metrics could not be loaded.";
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

    return html`
      <uui-box class="upgrade-banner-box">
        <div slot="headline" class="checklist-header-left">
          <umb-icon name="icon-wrench"></umb-icon>
          <span>Merchello v1 → v2 Upgrade Assistant</span>
          ${upgrade.blockerCount > 0
            ? html`<span class="upgrade-pill blocker">${upgrade.blockerCount} blocker${upgrade.blockerCount === 1 ? "" : "s"}</span>`
            : nothing}
          ${upgrade.warningCount > 0
            ? html`<span class="upgrade-pill warning">${upgrade.warningCount} warning${upgrade.warningCount === 1 ? "" : "s"}</span>`
            : nothing}
        </div>
        <div slot="header-actions" class="checklist-header-actions">
          <uui-button
            look="primary"
            compact
            label="Open Upgrade Assistant"
            @click=${() => {
              this._showUpgradeOverride = true;
            }}>
            Open Upgrade Assistant
          </uui-button>
          ${this._canWriteSettings && !upgrade.upgradeDismissed
            ? html`
                <uui-button
                  look="default"
                  compact
                  label="Dismiss upgrade reminder"
                  ?disabled=${this._isUpdatingUpgradeBanner}
                  @click=${this._dismissUpgradeBanner}>
                  Dismiss
                </uui-button>
              `
            : nothing}
        </div>
        <p class="upgrade-banner-copy">
          ${upgrade.legacyUnpaidInvoiceExpirationPaused
            ? "Automatic unpaid checkout invoice expiration is paused until you review pre-upgrade invoices. "
            : ""}
          ${upgrade.passedCount} of ${upgrade.totalChecks} v2 readiness checks passed${upgrade.autoFixableCount > 0
            ? ` (${upgrade.autoFixableCount} can be fixed in 1 click inside the assistant).`
            : "."}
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
          <span>Pending AI Proposals</span>
          <span class="mcp-warning-pill">
            ${formatNumber(this._pendingProposalsTotal, 0)} awaiting approval
          </span>
        </div>
        <div slot="header-actions" class="checklist-header-actions">
          ${this._canReadSettings
            ? html`
                <uui-button look="secondary" compact label="Open AI and MCP settings" href=${getStoreSettingsMcpHref()}>
                  AI &amp; MCP Settings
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
                    ? `Enter keys and save ${proposal.title}`
                    : `Review and apply ${proposal.title}`}
                  @click=${() => void this._openPendingProposal(proposal)}>
                  ${proposal.mode === "ProviderSecretHandoff" ? "Enter Keys & Save" : "Review & Apply"}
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
          <span>Getting Started</span>
          <uui-tag color=${allDone ? "positive" : "default"} look="secondary">
            ${completedCount} of ${totalCount} complete
          </uui-tag>
        </div>
        ${this._canWriteSettings
          ? html`
              <div slot="header-actions" class="checklist-header-actions">
                <uui-button
                  look="secondary"
                  compact
                  label="Set up with Claude or ChatGPT"
                  href=${getStoreSettingsMcpHref()}>
                  Set up with Claude / ChatGPT
                </uui-button>
                <uui-button
                  look="secondary"
                  compact
                  label="Re-run Setup Wizard"
                  @click=${() => (this._showWizardOverride = true)}>
                  Setup Wizard
                </uui-button>
                <uui-button
                  look="default"
                  compact
                  label="Dismiss getting started checklist"
                  ?disabled=${this._isUpdatingChecklist}
                  @click=${this._dismissChecklist}>
                  Dismiss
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
                  <uui-button
                    look=${item.isCompleted ? "default" : "secondary"}
                    compact
                    label=${item.actionLabel}
                    href=${getChecklistTargetHref(item.actionTarget)}>
                    ${item.actionLabel}
                  </uui-button>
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
      ? "All Stores Overview"
      : (status?.storeName || activeStore?.displayName || "Store Overview");

    return html`
      <umb-body-layout header-fit-height main-no-padding>
        <div class="content">
          <div class="overview-header">
            <div class="overview-title">
              <h2>${overviewHeading}</h2>
              ${isAllStores
                ? html`
                    <uui-tag color="default" look="secondary">
                      ${this.#storeController.stores.length} stores · Aggregate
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
                      ${isSimple ? "Simple Mode" : "Enterprise Mode"}
                    </uui-tag>
                  `}
            </div>
            <div class="overview-actions">
              ${isMultiStore && this._canReadSettings
                ? html`
                    <uui-button look="secondary" label="Manage Stores" href=${getStoresListHref()}>
                      Manage Stores
                    </uui-button>
                  `
                : nothing}
              ${this._canWriteSettings && status?.gettingStartedDismissed
                ? html`
                    <uui-button
                      look="secondary"
                      label="Run Setup Wizard"
                      @click=${() => {
                        this._showWizardOverride = true;
                      }}>
                      Setup Wizard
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
                      label="Open v1 to v2 Upgrade Assistant"
                      @click=${() => {
                        this._showUpgradeOverride = true;
                      }}>
                      Upgrade Assistant
                    </uui-button>
                  `
                : nothing}
              ${this._canReadSettings
                ? html`
                    <uui-button look="secondary" label="Store Settings" href=${getStoreSettingsHref()}>
                      Store Settings
                    </uui-button>
                  `
                : nothing}
              ${this._canReadCatalog
                ? html`
                    <uui-button look="primary" label="Manage Products" href=${getProductsListHref()}>
                      Manage Products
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
                  <uui-button look="secondary" compact label="Retry" @click=${() => void this._loadAll()}>
                    Retry
                  </uui-button>
                </div>
              `
            : nothing}

          ${this._canReadSettings ? this._renderUpgradeBannerCard() : nothing}

          ${this._renderPendingProposalsBannerCard()}

          ${this._canReadOrders && this._orderStats
            ? html`
                <div class="ops-triage-grid" aria-label="Daily operations triage">
                  <a class="ops-triage-card" href=${getOrdersListHref()}>
                    <span class="ops-triage-icon ops-triage-icon--orders"><uui-icon name="icon-receipt-dollar"></uui-icon></span>
                    <div class="ops-triage-body">
                      <span class="ops-triage-value">${formatNumber(this._orderStats.ordersToday)}</span>
                      <span class="ops-triage-label">Orders Today</span>
                    </div>
                  </a>
                  <a class="ops-triage-card" href=${getOrdersListHref()}>
                    <span class="ops-triage-icon ops-triage-icon--fulfilled"><uui-icon name="icon-truck"></uui-icon></span>
                    <div class="ops-triage-body">
                      <span class="ops-triage-value">${formatNumber(this._orderStats.ordersFulfilledToday)}</span>
                      <span class="ops-triage-label">Fulfilled Today</span>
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
                        Outstanding${this._orderStats.outstandingInvoiceCount ? ` (${formatNumber(this._orderStats.outstandingInvoiceCount)})` : ""}
                        ${this._orderStats.overdueInvoiceCount ? html` · <strong class="ops-overdue">${formatNumber(this._orderStats.overdueInvoiceCount)} overdue</strong>` : nothing}
                      </span>
                    </div>
                  </a>
                  ${this._canReadCatalog
                    ? html`
                        <a class="ops-triage-card" href=${getProductsListHref()}>
                          <span class="ops-triage-icon ops-triage-icon--catalog"><uui-icon name="icon-box"></uui-icon></span>
                          <div class="ops-triage-body">
                            <span class="ops-triage-value">${formatNumber(this._stats?.productCount ?? 0)}</span>
                            <span class="ops-triage-label">Catalog Products</span>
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
                  <uui-box headline="Orders">
                    <div class="stat-value">${formatNumber(this._stats?.ordersThisMonth ?? 0)}</div>
                    <div class="stat-label">This Month</div>
                    <div class="stat-change ${this._getChangeClass(this._stats?.ordersChangePercent ?? 0)}">
                      ${formatPercent(this._stats?.ordersChangePercent ?? 0)} from last month
                    </div>
                  </uui-box>

                  <uui-box headline="Revenue">
                    <div class="stat-value">
                      ${formatCurrency(this._stats?.revenueThisMonth ?? 0, currencyCode, currencySymbol)}
                    </div>
                    <div class="stat-label">This Month</div>
                    <div class="stat-change ${this._getChangeClass(this._stats?.revenueChangePercent ?? 0)}">
                      ${formatPercent(this._stats?.revenueChangePercent ?? 0)} from last month
                    </div>
                  </uui-box>

                  <uui-box headline="Products">
                    <div class="stat-value">${formatNumber(this._stats?.productCount ?? 0)}</div>
                    <div class="stat-label">Products in Catalog</div>
                    <div class="stat-change ${this._getChangeClass(this._stats?.productCountChange ?? 0)}">
                      ${(this._stats?.productCountChange ?? 0) !== 0
                        ? `${this._stats!.productCountChange > 0 ? "+" : ""}${this._stats!.productCountChange} this month`
                        : "No change"}
                    </div>
                  </uui-box>

                  <uui-box headline="Customers">
                    <div class="stat-value">${formatNumber(this._stats?.customerCount ?? 0)}</div>
                    <div class="stat-label">Unique Customers</div>
                    <div class="stat-change ${this._getChangeClass(this._stats?.customerCountChange ?? 0)}">
                      ${(this._stats?.customerCountChange ?? 0) !== 0
                        ? `${this._stats!.customerCountChange > 0 ? "+" : ""}${this._stats!.customerCountChange} ${this._stats!.customerCountChange > 0 ? "new " : ""}this month`
                        : "No new customers"}
                    </div>
                  </uui-box>
                </div>
              `
            : nothing}

          ${this._canReadOrders
            ? html`
                <uui-box headline="Recent Orders">
                  <uui-button slot="header-actions" look="secondary" compact label="View all orders" href=${getOrdersListHref()}>
                    View all orders
                  </uui-button>
                  ${this._recentOrders.length === 0
                    ? html`<p class="no-data">No orders yet. Once customers check out, recent orders will appear here.</p>`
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
