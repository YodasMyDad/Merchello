import {
  LitElement,
  css,
  html,
  nothing,
  customElement,
  state,
} from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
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
  getProductsListHref,
  getStoreSettingsHref,
  navigateToOrderDetail,
} from "@shared/utils/navigation.js";
import type {
  DashboardStatsDto,
  OrderClickEventDetail,
  OrderColumnKey,
  OrderListItemDto,
} from "@orders/types/order.types.js";
import type { StoreSetupStatusDto } from "@setup/types/setup.types.js";
import type { UpgradeStatusDto } from "@upgrade/types/upgrade.types.js";
import "@orders/components/order-table.element.js";
import "@setup/components/store-setup-wizard.element.js";
import "@upgrade/components/upgrade-assistant.element.js";

@customElement("merchello-overview-dashboard")
export class MerchelloOverviewDashboardElement extends UmbElementMixin(LitElement) {
  @state() private _setupStatus: StoreSetupStatusDto | null = null;
  @state() private _upgradeStatus: UpgradeStatusDto | null = null;
  @state() private _stats: DashboardStatsDto | null = null;
  @state() private _recentOrders: OrderListItemDto[] = [];
  @state() private _isLoading = true;
  @state() private _showWizardOverride = false;
  @state() private _showUpgradeOverride = false;
  @state() private _isUpdatingChecklist = false;
  @state() private _isUpdatingUpgradeBanner = false;
  @state() private _canReadOrders = false;
  @state() private _canReadStats = false;
  @state() private _canReadCatalog = false;
  @state() private _canReadSettings = false;
  @state() private _canWriteSettings = false;

  #isConnected = false;
  #isApplyingOwnSettings = false;
  #unsubscribeSettings?: () => void;
  #unsubscribePermissions?: () => void;

  private readonly _recentOrderColumns: OrderColumnKey[] = [
    "invoiceNumber",
    "customer",
    "date",
    "paymentStatus",
    "fulfillmentStatus",
    "total",
  ];

  override connectedCallback(): void {
    super.connectedCallback();
    this.#isConnected = true;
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

    const [statusResult] = await Promise.all([
      MerchelloApi.getSetupStatus(),
      getCurrentUserPermissions(),
    ]);
    if (!this.#isConnected) return;
    this._syncPermissions();

    if (statusResult.data) {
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
    const ordersPromise = this._canReadOrders
      ? MerchelloApi.getOrders({ pageSize: 10, sortBy: "date", sortDir: "desc" })
      : Promise.resolve({ data: undefined, error: undefined });

    const [statsResult, ordersResult] = await Promise.all([statsPromise, ordersPromise]);

    if (!this.#isConnected) return;

    if (statsResult.data) {
      this._stats = statsResult.data;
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

    if (this._setupStatus && this._canWriteSettings && (!this._setupStatus.setupCompleted || this._showWizardOverride)) {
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

    return html`
      <umb-body-layout header-fit-height main-no-padding>
        <div class="content">
          <div class="overview-header">
            <div class="overview-title">
              <h2>${status?.storeName || "Store Overview"}</h2>
              <uui-tag color=${isSimple ? "positive" : "default"} look="secondary">
                ${isSimple ? "Simple Mode" : "Enterprise Mode"}
              </uui-tag>
            </div>
            <div class="overview-actions">
              ${this._canReadSettings &&
              (this._upgradeStatus?.isV1UpgradeDetected || (this._upgradeStatus?.blockerCount ?? 0) > 0)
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

          ${this._canReadSettings ? this._renderUpgradeBannerCard() : nothing}

          ${this._canReadSettings ? this._renderGettingStartedCard() : nothing}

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
                        ? `+${this._stats!.customerCountChange} new this month`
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
