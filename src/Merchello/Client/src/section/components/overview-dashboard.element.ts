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
import { formatCurrency, formatPercent } from "@shared/utils/formatting.js";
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
import "@orders/components/order-table.element.js";
import "@setup/components/store-setup-wizard.element.js";

@customElement("merchello-overview-dashboard")
export class MerchelloOverviewDashboardElement extends UmbElementMixin(LitElement) {
  @state() private _setupStatus: StoreSetupStatusDto | null = null;
  @state() private _stats: DashboardStatsDto | null = null;
  @state() private _recentOrders: OrderListItemDto[] = [];
  @state() private _isLoading = true;
  @state() private _showWizardOverride = false;
  @state() private _isUpdatingChecklist = false;

  #isConnected = false;
  #isApplyingOwnSettings = false;
  #unsubscribeSettings?: () => void;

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
    void this._loadAll();
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    this.#isConnected = false;
    this.#unsubscribeSettings?.();
    this.#unsubscribeSettings = undefined;
  }

  private async _loadAll(): Promise<void> {
    this._isLoading = true;

    const statusResult = await MerchelloApi.getSetupStatus();
    if (!this.#isConnected) return;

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

      if (statusResult.data.setupCompleted) {
        await this._loadDashboardMetrics();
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
    const [statsResult, ordersResult] = await Promise.all([
      MerchelloApi.getDashboardStats(),
      MerchelloApi.getOrders({ pageSize: 10, sortBy: "date", sortDir: "desc" }),
    ]);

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
        <div slot="header" class="checklist-header">
          <div class="checklist-header-left">
            <umb-icon name="icon-flag"></umb-icon>
            <strong>Getting Started</strong>
            <uui-tag color=${allDone ? "positive" : "default"} look="secondary">
              ${completedCount} of ${totalCount} complete
            </uui-tag>
          </div>
          <div class="checklist-header-actions">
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
        </div>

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
                    look=${item.isCompleted ? "secondary" : "outline"}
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

    if (this._setupStatus && (!this._setupStatus.setupCompleted || this._showWizardOverride)) {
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
              <uui-button look="secondary" label="Store Settings" href=${getStoreSettingsHref()}>
                Store Settings
              </uui-button>
              <uui-button look="primary" label="Products" href=${getProductsListHref()}>
                Manage Products
              </uui-button>
            </div>
          </div>

          ${this._renderGettingStartedCard()}

          <div class="stats-grid">
            <uui-box headline="Orders">
              <div class="stat-value">${this._stats?.ordersThisMonth ?? 0}</div>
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
              <div class="stat-value">${this._stats?.productCount ?? 0}</div>
              <div class="stat-label">Active Products</div>
              <div class="stat-change ${this._getChangeClass(this._stats?.productCountChange ?? 0)}">
                ${(this._stats?.productCountChange ?? 0) !== 0
                  ? `${this._stats!.productCountChange > 0 ? "+" : ""}${this._stats!.productCountChange} this month`
                  : "No change"}
              </div>
            </uui-box>

            <uui-box headline="Customers">
              <div class="stat-value">${this._stats?.customerCount ?? 0}</div>
              <div class="stat-label">Unique Customers</div>
              <div class="stat-change ${this._getChangeClass(this._stats?.customerCountChange ?? 0)}">
                ${(this._stats?.customerCountChange ?? 0) !== 0
                  ? `+${this._stats!.customerCountChange} new this month`
                  : "No new customers"}
              </div>
            </uui-box>
          </div>

          <uui-box>
            <div slot="header" class="recent-orders-header">
              <strong>Recent Orders</strong>
              <uui-button look="secondary" compact label="View all orders" href=${getOrdersListHref()}>
                View all orders
              </uui-button>
            </div>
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
