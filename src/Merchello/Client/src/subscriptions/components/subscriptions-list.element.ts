import { LitElement, html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import { MerchelloApi } from "@api/merchello-api.js";
import type {
  SubscriptionListItemDto,
  SubscriptionMetricsDto,
  SubscriptionStatus,
} from "@subscriptions/types/subscription.types.js";

export function formatSubscriptionCadence(interval: string, count: number): string {
  const unit = interval.toLowerCase();
  if (count <= 1) {
    return unit === "daily"
      ? "Daily"
      : unit === "weekly"
        ? "Weekly"
        : unit === "yearly"
          ? "Yearly"
          : "Monthly";
  }
  const pluralUnit =
    unit === "daily"
      ? "days"
      : unit === "weekly"
        ? "weeks"
        : unit === "yearly"
          ? "years"
          : "months";
  return `Every ${count} ${pluralUnit}`;
}

export function getSubscriptionStatusColor(
  status: SubscriptionStatus,
): "positive" | "warning" | "danger" | "default" {
  switch (status) {
    case "Active":
      return "positive";
    case "Trialing":
    case "Paused":
      return "warning";
    case "PastDue":
    case "Cancelled":
      return "danger";
    default:
      return "default";
  }
}

@customElement("merchello-subscriptions-list")
export class MerchelloSubscriptionsListElement extends UmbElementMixin(LitElement) {
  @state() private _loading = true;
  @state() private _items: SubscriptionListItemDto[] = [];
  @state() private _metrics: SubscriptionMetricsDto | null = null;
  @state() private _search = "";
  @state() private _statusFilter = "";
  @state() private _page = 1;
  @state() private _totalPages = 1;
  @state() private _totalItems = 0;
  @state() private _busyId: string | null = null;

  #notificationContext?: UmbNotificationContext;

  constructor() {
    super();
    this.consumeContext(UMB_NOTIFICATION_CONTEXT, (ctx) => {
      this.#notificationContext = ctx;
    });
  }

  override connectedCallback(): void {
    super.connectedCallback();
    void this._loadData();
  }

  private async _loadData(): Promise<void> {
    this._loading = true;
    try {
      const [pageRes, metricsRes] = await Promise.all([
        MerchelloApi.getSubscriptions({
          page: this._page,
          pageSize: 25,
          search: this._search || undefined,
          status: this._statusFilter || undefined,
        }),
        MerchelloApi.getSubscriptionMetrics(),
      ]);

      if (pageRes.data) {
        this._items = pageRes.data.items;
        this._totalPages = Math.max(1, pageRes.data.totalPages);
        this._totalItems = pageRes.data.totalItems;
      }
      if (metricsRes.data) {
        this._metrics = metricsRes.data;
      }
    } finally {
      this._loading = false;
    }
  }

  private async _handlePause(id: string): Promise<void> {
    this._busyId = id;
    try {
      const res = await MerchelloApi.pauseSubscription(id);
      if (res.error) {
        this.#notificationContext?.peek("danger", { data: { headline: "Pause failed", message: res.error.message } });
        return;
      }
      this.#notificationContext?.peek("positive", {
        data: { headline: "Subscription paused", message: "Billing collection has been paused." },
      });
      await this._loadData();
    } finally {
      this._busyId = null;
    }
  }

  private async _handleResume(id: string): Promise<void> {
    this._busyId = id;
    try {
      const res = await MerchelloApi.resumeSubscription(id);
      if (res.error) {
        this.#notificationContext?.peek("danger", { data: { headline: "Resume failed", message: res.error.message } });
        return;
      }
      this.#notificationContext?.peek("positive", {
        data: { headline: "Subscription resumed", message: "Billing collection has resumed." },
      });
      await this._loadData();
    } finally {
      this._busyId = null;
    }
  }

  private async _handleCancel(id: string, atPeriodEnd: boolean): Promise<void> {
    this._busyId = id;
    try {
      const res = await MerchelloApi.cancelSubscription(id, { cancelAtPeriodEnd: atPeriodEnd });
      if (res.error) {
        this.#notificationContext?.peek("danger", { data: { headline: "Cancel failed", message: res.error.message } });
        return;
      }
      this.#notificationContext?.peek("positive", {
        data: {
          headline: atPeriodEnd ? "Scheduled cancellation at period end" : "Subscription cancelled",
          message: atPeriodEnd
            ? "The subscription will cancel at the end of the current period."
            : "The subscription has been cancelled immediately.",
        },
      });
      await this._loadData();
    } finally {
      this._busyId = null;
    }
  }

  override render() {
    return html`
      <umb-body-layout header-transparent>
        <div class="container">
          ${this._metrics ? this._renderMetrics(this._metrics) : nothing}

          <uui-box headline="Recurring Subscriptions (${this._totalItems})">
            <div class="toolbar">
              <uui-input
                label="Search subscriptions"
                placeholder="Search customer email, plan, or provider ID..."
                .value=${this._search}
                @input=${(e: Event) => {
                  this._search = (e.target as HTMLInputElement).value;
                }}
                @keydown=${(e: KeyboardEvent) => {
                  if (e.key === "Enter") {
                    this._page = 1;
                    void this._loadData();
                  }
                }}
              ></uui-input>

              <select
                class="status-select"
                aria-label="Filter by status"
                .value=${this._statusFilter}
                @change=${(e: Event) => {
                  this._statusFilter = (e.target as HTMLSelectElement).value;
                  this._page = 1;
                  void this._loadData();
                }}
              >
                <option value="">All statuses</option>
                <option value="Active">Active</option>
                <option value="Trialing">Trialing</option>
                <option value="PastDue">Past Due</option>
                <option value="Paused">Paused</option>
                <option value="Cancelled">Cancelled</option>
                <option value="Ended">Ended</option>
              </select>

              <uui-button
                look="secondary"
                label="Refresh"
                @click=${() => void this._loadData()}
              >
                Refresh
              </uui-button>
            </div>

            ${this._loading
              ? html`<div class="loader"><uui-loader></uui-loader></div>`
              : this._items.length === 0
                ? html`<p class="empty">No subscriptions match the current filters.</p>`
                : html`
                    <uui-table>
                      <uui-table-head>
                        <uui-table-head-cell>Plan</uui-table-head-cell>
                        <uui-table-head-cell>Customer</uui-table-head-cell>
                        <uui-table-head-cell>Status</uui-table-head-cell>
                        <uui-table-head-cell>Cadence</uui-table-head-cell>
                        <uui-table-head-cell>Amount</uui-table-head-cell>
                        <uui-table-head-cell>Gateway</uui-table-head-cell>
                        <uui-table-head-cell>Next Billing</uui-table-head-cell>
                        <uui-table-head-cell>Actions</uui-table-head-cell>
                      </uui-table-head>
                      ${this._items.map(
                        (sub) => html`
                          <uui-table-row>
                            <uui-table-cell>
                              <strong>${sub.planName}</strong>
                              <div class="subtext">Qty ${sub.quantity}</div>
                            </uui-table-cell>
                            <uui-table-cell>
                              <div>${sub.customerName || sub.customerEmail}</div>
                              <div class="subtext">${sub.customerEmail}</div>
                            </uui-table-cell>
                            <uui-table-cell>
                              <uui-tag color=${getSubscriptionStatusColor(sub.status)}>${sub.status}</uui-tag>
                              ${sub.cancelAtPeriodEnd
                                ? html`<div class="subtext">Cancels at period end</div>`
                                : nothing}
                            </uui-table-cell>
                            <uui-table-cell>
                              ${formatSubscriptionCadence(sub.billingInterval, sub.billingIntervalCount)}
                            </uui-table-cell>
                            <uui-table-cell>
                              ${sub.currencyCode} ${sub.amount.toFixed(2)}
                            </uui-table-cell>
                            <uui-table-cell>${sub.paymentProviderAlias}</uui-table-cell>
                            <uui-table-cell>
                              ${sub.nextBillingDate
                                ? new Date(sub.nextBillingDate).toLocaleDateString()
                                : "—"}
                            </uui-table-cell>
                            <uui-table-cell>
                              <div class="row-actions">
                                ${sub.status === "Active"
                                  ? html`
                                      <uui-button
                                        compact
                                        look="secondary"
                                        label="Pause"
                                        ?disabled=${this._busyId === sub.id}
                                        @click=${() => void this._handlePause(sub.id)}
                                      >
                                        Pause
                                      </uui-button>
                                    `
                                  : nothing}
                                ${sub.status === "Paused"
                                  ? html`
                                      <uui-button
                                        compact
                                        look="primary"
                                        label="Resume"
                                        ?disabled=${this._busyId === sub.id}
                                        @click=${() => void this._handleResume(sub.id)}
                                      >
                                        Resume
                                      </uui-button>
                                    `
                                  : nothing}
                                ${sub.status !== "Cancelled" && sub.status !== "Ended"
                                  ? html`
                                      <uui-button
                                        compact
                                        look="outline"
                                        color="danger"
                                        label="Cancel"
                                        ?disabled=${this._busyId === sub.id}
                                        @click=${() => void this._handleCancel(sub.id, true)}
                                      >
                                        Cancel
                                      </uui-button>
                                    `
                                  : nothing}
                              </div>
                            </uui-table-cell>
                          </uui-table-row>
                        `,
                      )}
                    </uui-table>
                  `}

            ${this._totalPages > 1
              ? html`
                  <div class="pagination">
                    <uui-button
                      look="secondary"
                      label="Previous"
                      ?disabled=${this._page <= 1}
                      @click=${() => {
                        this._page -= 1;
                        void this._loadData();
                      }}
                    >
                      Previous
                    </uui-button>
                    <span>Page ${this._page} of ${this._totalPages}</span>
                    <uui-button
                      look="secondary"
                      label="Next"
                      ?disabled=${this._page >= this._totalPages}
                      @click=${() => {
                        this._page += 1;
                        void this._loadData();
                      }}
                    >
                      Next
                    </uui-button>
                  </div>
                `
              : nothing}
          </uui-box>
        </div>
      </umb-body-layout>
    `;
  }

  private _renderMetrics(m: SubscriptionMetricsDto) {
    return html`
      <div class="kpi-grid">
        <uui-box>
          <div class="kpi-label">Active</div>
          <div class="kpi-value">${m.activeCount}</div>
        </uui-box>
        <uui-box>
          <div class="kpi-label">Trialing</div>
          <div class="kpi-value">${m.trialingCount}</div>
        </uui-box>
        <uui-box>
          <div class="kpi-label">Past Due</div>
          <div class="kpi-value warn">${m.pastDueCount}</div>
        </uui-box>
        <uui-box>
          <div class="kpi-label">Paused</div>
          <div class="kpi-value">${m.pausedCount}</div>
        </uui-box>
        <uui-box>
          <div class="kpi-label">Est. MRR</div>
          <div class="kpi-value">${m.storeCurrencyCode} ${m.monthlyRecurringRevenueInStoreCurrency.toFixed(2)}</div>
        </uui-box>
      </div>
    `;
  }

  static override readonly styles = css`
    .container {
      display: grid;
      gap: var(--uui-size-space-5);
      padding: var(--uui-size-space-5);
    }
    .kpi-grid {
      display: grid;
      grid-template-columns: repeat(auto-fit, minmax(160px, 1fr));
      gap: var(--uui-size-space-4);
    }
    .kpi-label {
      font-size: var(--uui-type-small-size);
      color: var(--uui-color-text-alt);
      margin-bottom: var(--uui-size-space-2);
    }
    .kpi-value {
      font-size: 1.5rem;
      font-weight: 700;
    }
    .kpi-value.warn {
      color: var(--uui-color-danger);
    }
    .toolbar {
      display: flex;
      flex-wrap: wrap;
      gap: var(--uui-size-space-3);
      margin-bottom: var(--uui-size-space-4);
      align-items: center;
    }
    .toolbar uui-input {
      flex: 1 1 260px;
    }
    .status-select {
      padding: 6px 10px;
      border-radius: var(--uui-border-radius);
      border: 1px solid var(--uui-color-border);
      background: var(--uui-color-surface);
      color: var(--uui-color-text);
    }
    .subtext {
      font-size: var(--uui-type-small-size);
      color: var(--uui-color-text-alt);
    }
    .row-actions {
      display: flex;
      gap: var(--uui-size-space-2);
    }
    .loader {
      display: flex;
      justify-content: center;
      padding: var(--uui-size-space-6);
    }
    .empty {
      color: var(--uui-color-text-alt);
    }
    .pagination {
      display: flex;
      align-items: center;
      justify-content: flex-end;
      gap: var(--uui-size-space-3);
      margin-top: var(--uui-size-space-4);
    }
  `;
}

export default MerchelloSubscriptionsListElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-subscriptions-list": MerchelloSubscriptionsListElement;
  }
}
