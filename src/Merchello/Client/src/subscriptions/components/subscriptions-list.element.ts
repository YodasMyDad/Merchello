import { LitElement, html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { UMB_CONFIRM_MODAL, UMB_MODAL_MANAGER_CONTEXT } from "@umbraco-cms/backoffice/modal";
import type { UmbModalManagerContext } from "@umbraco-cms/backoffice/modal";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import { MerchelloApi } from "@api/merchello-api.js";
import { formatCurrency } from "@shared/utils/formatting.js";
import {
  getActiveBackofficeLocale,
  localizeStatusLabel,
  localizeTerm,
  lookupLocalizedTerm,
} from "@localization/utils/localize.js";
import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import { MerchelloPermissionsController } from "@permissions/controllers/permissions.controller.js";
import {
  normalizeBillingInterval,
  normalizeSubscriptionStatus,
  type BillingInterval,
  type SubscriptionDetailDto,
  type SubscriptionListItemDto,
  type SubscriptionMetricsDto,
  type SubscriptionStatus,
} from "@subscriptions/types/subscription.types.js";

export function formatSubscriptionCadence(interval: BillingInterval | number | string, count: number): string {
  const normalized = normalizeBillingInterval(interval).toLowerCase();
  if (count <= 1) {
    if (normalized === "daily") {
      return lookupLocalizedTerm("merchelloSubscriptions_cadenceDaily") ?? "Daily";
    }
    if (normalized === "weekly") {
      return lookupLocalizedTerm("merchelloSubscriptions_cadenceWeekly") ?? "Weekly";
    }
    if (normalized === "yearly") {
      return lookupLocalizedTerm("merchelloSubscriptions_cadenceYearly") ?? "Yearly";
    }
    return lookupLocalizedTerm("merchelloSubscriptions_cadenceMonthly") ?? "Monthly";
  }
  if (normalized === "daily") {
    return lookupLocalizedTerm("merchelloSubscriptions_cadenceEveryDays", count) ?? `Every ${count} days`;
  }
  if (normalized === "weekly") {
    return lookupLocalizedTerm("merchelloSubscriptions_cadenceEveryWeeks", count) ?? `Every ${count} weeks`;
  }
  if (normalized === "yearly") {
    return lookupLocalizedTerm("merchelloSubscriptions_cadenceEveryYears", count) ?? `Every ${count} years`;
  }
  return lookupLocalizedTerm("merchelloSubscriptions_cadenceEveryMonths", count) ?? `Every ${count} months`;
}

export function getSubscriptionStatusColor(
  status: SubscriptionStatus | number | string,
): "positive" | "warning" | "danger" | "default" {
  switch (normalizeSubscriptionStatus(status)) {
    case "Active":
      return "positive";
    case "Trialing":
    case "Paused":
      return "warning";
    case "PastDue":
    case "Cancelled":
    case "Unpaid":
      return "danger";
    default:
      return "default";
  }
}

@customElement("merchello-subscriptions-list")
export class MerchelloSubscriptionsListElement extends UmbElementMixin(LitElement) {
  @state() private _loading = true;
  @state() private _errorMessage: string | null = null;
  @state() private _items: SubscriptionListItemDto[] = [];
  @state() private _selected: SubscriptionDetailDto | null = null;
  @state() private _editQuantity = "1";
  @state() private _metrics: SubscriptionMetricsDto | null = null;
  @state() private _search = "";
  @state() private _statusFilter = "";
  @state() private _page = 1;
  @state() private _totalPages = 1;
  @state() private _totalItems = 0;
  @state() private _busyId: string | null = null;

  #notificationContext?: UmbNotificationContext;
  #modalManager?: UmbModalManagerContext;
  #permissions = new MerchelloPermissionsController(this);
  #loadRequestId = 0;
  #selectRequestId = 0;
  private readonly _onStoreChanged = () => {
    this.#selectRequestId++;
    this._selected = null;
    this._items = [];
    this._metrics = null;
    this._totalItems = 0;
    this._totalPages = 1;
    this._page = 1;
    void this._loadData();
  };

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
    window.addEventListener("merchello:store-changed", this._onStoreChanged);
    void this._loadData();
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    window.removeEventListener("merchello:store-changed", this._onStoreChanged);
  }

  private get _canWrite(): boolean {
    return this.#permissions.has(MERCHELLO_PERMISSIONS.ordersWrite);
  }

  private async _loadData(): Promise<void> {
    const requestId = ++this.#loadRequestId;
    this._loading = true;
    this._errorMessage = null;
    try {
      const [pageRes, metricsRes] = await Promise.all([
        MerchelloApi.getSubscriptions({
          page: this._page,
          pageSize: 25,
          search: this._search || undefined,
          status: this._statusFilter ? Number(this._statusFilter) : undefined,
        }),
        MerchelloApi.getSubscriptionMetrics(),
      ]);

      if (!this.isConnected || requestId !== this.#loadRequestId) return;
      if (pageRes.error) {
        this._errorMessage = pageRes.error.message;
      } else if (pageRes.data) {
        this._items = pageRes.data.items;
        this._totalPages = Math.max(1, pageRes.data.totalPages);
        this._totalItems = pageRes.data.totalItems;
      }
      if (metricsRes.data) {
        this._metrics = metricsRes.data;
      }
    } finally {
      if (this.isConnected && requestId === this.#loadRequestId) {
        this._loading = false;
      }
    }
  }

  private _localizeSubscriptionStatus(
    status: SubscriptionStatus | number | string,
    statusLabel?: string,
  ): string {
    const statusName = normalizeSubscriptionStatus(status);
    if (statusName === "Ended" || (statusLabel ?? "").trim().toLowerCase() === "ended") {
      return localizeTerm(this, "merchelloSubscriptions_statusEnded", "Ended");
    }
    if (statusName === "PastDue") {
      return localizeTerm(this, "merchelloStatus_pastDue", "Past Due");
    }
    return localizeStatusLabel(this, statusLabel || statusName);
  }

  private async _selectSubscription(id: string): Promise<void> {
    const requestId = ++this.#selectRequestId;
    this._busyId = id;
    try {
      const { data, error } = await MerchelloApi.getSubscription(id);
      if (!this.isConnected || requestId !== this.#selectRequestId) return;
      if (error || !data) {
        this.#notificationContext?.peek("danger", {
          data: {
            headline: localizeTerm(this, "merchelloStatus_error", "Error"),
            message:
              error?.message ??
              localizeTerm(this, "merchelloSubscriptions_unableToLoadDetails", "Unable to load subscription details."),
          },
        });
        return;
      }
      this._selected = data;
      this._editQuantity = String(data.quantity);
    } finally {
      if (this.isConnected && requestId === this.#selectRequestId) {
        this._busyId = null;
      }
    }
  }

  private async _handleUpdateQuantity(): Promise<void> {
    if (this._busyId !== null || !this._selected || !this._canWrite) return;
    const qty = Number.parseInt(this._editQuantity, 10);
    if (!Number.isFinite(qty) || qty < 1) {
      this.#notificationContext?.peek("warning", {
        data: {
          headline: localizeTerm(this, "merchelloSubscriptions_invalidQuantity", "Invalid quantity"),
          message: localizeTerm(this, "merchelloSubscriptions_quantityMinimum", "Quantity must be at least 1."),
        },
      });
      return;
    }
    this._busyId = this._selected.id;
    try {
      const { data, error } = await MerchelloApi.updateSubscriptionQuantity(this._selected.id, qty);
      if (!this.isConnected) return;
      if (error || !data) {
        this.#notificationContext?.peek("danger", {
          data: {
            headline: localizeTerm(this, "merchelloSubscriptions_updateFailed", "Update failed"),
            message:
              error?.message ??
              localizeTerm(this, "merchelloSubscriptions_unableToUpdateQuantity", "Unable to update seat quantity."),
          },
        });
        return;
      }
      this._selected = data;
      this._editQuantity = String(data.quantity);
      this.#notificationContext?.peek("positive", {
        data: {
          headline: localizeTerm(this, "merchelloSubscriptions_quantityUpdated", "Quantity updated"),
          message:
            data.quantity === 1
              ? localizeTerm(this, "merchelloSubscriptions_quantityUpdatedSingular", "Subscription updated to %0% seat.", data.quantity)
              : localizeTerm(this, "merchelloSubscriptions_quantityUpdatedPlural", "Subscription updated to %0% seats.", data.quantity),
        },
      });
      await this._loadData();
    } finally {
      this._busyId = null;
    }
  }

  private async _handlePause(id: string): Promise<void> {
    if (this._busyId !== null || !this._canWrite) return;
    this._busyId = id;
    try {
      const res = await MerchelloApi.pauseSubscription(id);
      if (res.error) {
        this.#notificationContext?.peek("danger", {
          data: {
            headline: localizeTerm(this, "merchelloSubscriptions_pauseFailed", "Pause failed"),
            message: res.error.message,
          },
        });
        return;
      }
      this.#notificationContext?.peek("positive", {
        data: {
          headline: localizeTerm(this, "merchelloSubscriptions_pausedHeadline", "Subscription paused"),
          message: localizeTerm(this, "merchelloSubscriptions_pausedMessage", "Billing collection has been paused."),
        },
      });
      if (this._selected?.id === id && res.data) {
        this._selected = res.data;
      }
      await this._loadData();
    } finally {
      this._busyId = null;
    }
  }

  private async _handleResume(id: string): Promise<void> {
    if (this._busyId !== null || !this._canWrite) return;
    this._busyId = id;
    try {
      const res = await MerchelloApi.resumeSubscription(id);
      if (res.error) {
        this.#notificationContext?.peek("danger", {
          data: {
            headline: localizeTerm(this, "merchelloSubscriptions_resumeFailed", "Resume failed"),
            message: res.error.message,
          },
        });
        return;
      }
      this.#notificationContext?.peek("positive", {
        data: {
          headline: localizeTerm(this, "merchelloSubscriptions_resumedHeadline", "Subscription resumed"),
          message: localizeTerm(this, "merchelloSubscriptions_resumedMessage", "Billing collection has resumed."),
        },
      });
      if (this._selected?.id === id && res.data) {
        this._selected = res.data;
      }
      await this._loadData();
    } finally {
      this._busyId = null;
    }
  }

  private async _handleCancel(sub: SubscriptionListItemDto, atPeriodEnd: boolean): Promise<void> {
    if (this._busyId !== null || !this._canWrite) return;
    if (this.#modalManager) {
      const modal = this.#modalManager.open(this, UMB_CONFIRM_MODAL, {
        data: {
          headline: atPeriodEnd
            ? localizeTerm(this, "merchelloSubscriptions_cancelAtPeriodEndHeadline", "Cancel Subscription at Period End")
            : localizeTerm(this, "merchelloSubscriptions_cancelImmediatelyHeadline", "Cancel Subscription Immediately"),
          content: atPeriodEnd
            ? localizeTerm(
                this,
                "merchelloSubscriptions_cancelAtPeriodEndConfirm",
                'Schedule "%0%" for %1% to cancel at the end of the current billing period?',
                sub.planName,
                sub.customerEmail
              )
            : localizeTerm(
                this,
                "merchelloSubscriptions_cancelImmediatelyConfirm",
                'Immediately cancel "%0%" for %1%? Recurring billing will stop immediately.',
                sub.planName,
                sub.customerEmail
              ),
          confirmLabel: atPeriodEnd
            ? localizeTerm(this, "merchelloSubscriptions_scheduleCancellation", "Schedule Cancellation")
            : localizeTerm(this, "merchelloSubscriptions_cancelImmediately", "Cancel Immediately"),
          color: "danger",
        },
      });
      try {
        await modal.onSubmit();
      } catch {
        return;
      }
    }

    if (this._busyId !== null || !this.isConnected) return;
    this._busyId = sub.id;
    try {
      const res = await MerchelloApi.cancelSubscription(sub.id, { cancelAtPeriodEnd: atPeriodEnd });
      if (res.error) {
        this.#notificationContext?.peek("danger", {
          data: {
            headline: localizeTerm(this, "merchelloSubscriptions_cancelFailed", "Cancel failed"),
            message: res.error.message,
          },
        });
        return;
      }
      this.#notificationContext?.peek("positive", {
        data: {
          headline: atPeriodEnd
            ? localizeTerm(this, "merchelloSubscriptions_scheduledCancellationHeadline", "Scheduled cancellation at period end")
            : localizeTerm(this, "merchelloSubscriptions_cancelledHeadline", "Subscription cancelled"),
          message: atPeriodEnd
            ? localizeTerm(
                this,
                "merchelloSubscriptions_scheduledCancellationMessage",
                "The subscription will cancel at the end of the current period."
              )
            : localizeTerm(
                this,
                "merchelloSubscriptions_cancelledImmediatelyMessage",
                "The subscription has been cancelled immediately."
              ),
        },
      });
      if (this._selected?.id === sub.id && res.data) {
        this._selected = res.data;
      }
      await this._loadData();
    } finally {
      this._busyId = null;
    }
  }

  override render() {
    const locale = getActiveBackofficeLocale(this);
    const refreshLabel = localizeTerm(this, "merchelloCommon_refresh", "Refresh");
    const detailsLabel = localizeTerm(this, "merchelloSubscriptions_details", "Details");
    const pauseLabel = localizeTerm(this, "merchelloCommon_pause", "Pause");
    const resumeLabel = localizeTerm(this, "merchelloCommon_resume", "Resume");
    const cancelLabel = localizeTerm(this, "merchelloCommon_cancel", "Cancel");
    const previousLabel = localizeTerm(this, "merchelloCommon_previous", "Previous");
    const nextLabel = localizeTerm(this, "merchelloCommon_next", "Next");

    return html`
      <umb-body-layout header-transparent>
        <div class="container">
          ${this._metrics ? this._renderMetrics(this._metrics) : nothing}

          <div class="layout">
            <uui-box headline=${localizeTerm(this, "merchelloSubscriptions_listHeadline", "Recurring Subscriptions (%0%)", this._totalItems)}>
              <div class="toolbar">
                <uui-input
                  label=${localizeTerm(this, "merchelloSubscriptions_searchLabel", "Search subscriptions")}
                  placeholder=${localizeTerm(this, "merchelloSubscriptions_searchPlaceholder", "Search customer email, plan, or provider ID...")}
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
                  aria-label=${localizeTerm(this, "merchelloSubscriptions_filterByStatus", "Filter by status")}
                  .value=${this._statusFilter}
                  @change=${(e: Event) => {
                    this._statusFilter = (e.target as HTMLSelectElement).value;
                    this._page = 1;
                    void this._loadData();
                  }}
                >
                  <option value="">${localizeTerm(this, "merchelloSubscriptions_allStatuses", "All statuses")}</option>
                  <option value="20">${localizeTerm(this, "merchelloStatus_active", "Active")}</option>
                  <option value="10">${localizeTerm(this, "merchelloStatus_trialing", "Trialing")}</option>
                  <option value="30">${localizeTerm(this, "merchelloStatus_pastDue", "Past Due")}</option>
                  <option value="40">${localizeTerm(this, "merchelloStatus_paused", "Paused")}</option>
                  <option value="50">${localizeTerm(this, "merchelloStatus_cancelled", "Cancelled")}</option>
                  <option value="60">${localizeTerm(this, "merchelloSubscriptions_statusEnded", "Ended")}</option>
                  <option value="70">${localizeTerm(this, "merchelloStatus_unpaid", "Unpaid")}</option>
                </select>

                <uui-button
                  look="secondary"
                  label=${refreshLabel}
                  @click=${() => void this._loadData()}
                >
                  ${refreshLabel}
                </uui-button>
              </div>

              ${this._errorMessage
                ? html`<div class="error-banner" role="alert">${this._errorMessage}</div>`
                : nothing}

              ${this._loading
                ? html`<div class="loader"><uui-loader></uui-loader></div>`
                : this._items.length === 0
                  ? html`<p class="empty">${localizeTerm(this, "merchelloSubscriptions_emptyFiltered", "No subscriptions match the current filters.")}</p>`
                  : html`
                      <uui-table>
                        <uui-table-head>
                          <uui-table-head-cell>${localizeTerm(this, "merchelloSubscriptions_colPlan", "Plan")}</uui-table-head-cell>
                          <uui-table-head-cell>${localizeTerm(this, "merchelloSubscriptions_colCustomer", "Customer")}</uui-table-head-cell>
                          <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_status", "Status")}</uui-table-head-cell>
                          <uui-table-head-cell>${localizeTerm(this, "merchelloSubscriptions_colCadence", "Cadence")}</uui-table-head-cell>
                          <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_amount", "Amount")}</uui-table-head-cell>
                          <uui-table-head-cell>${localizeTerm(this, "merchelloSubscriptions_colGateway", "Gateway")}</uui-table-head-cell>
                          <uui-table-head-cell>${localizeTerm(this, "merchelloSubscriptions_colNextBilling", "Next Billing")}</uui-table-head-cell>
                          <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_actions", "Actions")}</uui-table-head-cell>
                        </uui-table-head>
                        ${this._items.map((sub) => {
                          const statusName = normalizeSubscriptionStatus(sub.status);
                          return html`
                            <uui-table-row
                              class="clickable"
                              @click=${() => void this._selectSubscription(sub.id)}
                            >
                              <uui-table-cell>
                                <strong>${sub.planName}</strong>
                                <div class="subtext">${localizeTerm(this, "merchelloSubscriptions_qtyCount", "Qty %0%", sub.quantity)}</div>
                              </uui-table-cell>
                              <uui-table-cell>
                                <div>${sub.customerName || sub.customerEmail}</div>
                                <div class="subtext">${sub.customerEmail}</div>
                              </uui-table-cell>
                              <uui-table-cell>
                                <uui-tag color=${getSubscriptionStatusColor(sub.status)}>
                                  ${this._localizeSubscriptionStatus(sub.status, sub.statusLabel)}
                                </uui-tag>
                                ${sub.cancelAtPeriodEnd
                                  ? html`<div class="subtext">${localizeTerm(this, "merchelloSubscriptions_cancelsAtPeriodEnd", "Cancels at period end")}</div>`
                                  : nothing}
                              </uui-table-cell>
                              <uui-table-cell>
                                ${formatSubscriptionCadence(sub.billingInterval, sub.billingIntervalCount)}
                              </uui-table-cell>
                              <uui-table-cell>
                                ${formatCurrency(sub.amount, sub.currencyCode)}
                              </uui-table-cell>
                              <uui-table-cell>${sub.paymentProviderAlias}</uui-table-cell>
                              <uui-table-cell>
                                ${sub.nextBillingDate
                                  ? new Date(sub.nextBillingDate).toLocaleDateString(locale)
                                  : "—"}
                              </uui-table-cell>
                              <uui-table-cell @click=${(e: Event) => e.stopPropagation()}>
                                <div class="row-actions">
                                  <uui-button
                                    compact
                                    look="secondary"
                                    label=${detailsLabel}
                                    @click=${() => void this._selectSubscription(sub.id)}
                                  >
                                    ${detailsLabel}
                                  </uui-button>
                                  ${this._canWrite && statusName === "Active"
                                    ? html`
                                        <uui-button
                                          compact
                                          look="secondary"
                                          label=${pauseLabel}
                                          ?disabled=${this._busyId === sub.id}
                                          @click=${() => void this._handlePause(sub.id)}
                                        >
                                          ${pauseLabel}
                                        </uui-button>
                                      `
                                    : nothing}
                                  ${this._canWrite && statusName === "Paused"
                                    ? html`
                                        <uui-button
                                          compact
                                          look="primary"
                                          label=${resumeLabel}
                                          ?disabled=${this._busyId === sub.id}
                                          @click=${() => void this._handleResume(sub.id)}
                                        >
                                          ${resumeLabel}
                                        </uui-button>
                                      `
                                    : nothing}
                                  ${this._canWrite && statusName !== "Cancelled" && statusName !== "Ended"
                                    ? html`
                                        <uui-button
                                          compact
                                          look="outline"
                                          color="danger"
                                          label=${cancelLabel}
                                          ?disabled=${this._busyId === sub.id}
                                          @click=${() => void this._handleCancel(sub, true)}
                                        >
                                          ${cancelLabel}
                                        </uui-button>
                                      `
                                    : nothing}
                                </div>
                              </uui-table-cell>
                            </uui-table-row>
                          `;
                        })}
                      </uui-table>
                    `}

              ${this._totalPages > 1
                ? html`
                    <div class="pagination">
                      <uui-button
                        look="secondary"
                        label=${previousLabel}
                        ?disabled=${this._page <= 1}
                        @click=${() => {
                          this._page -= 1;
                          void this._loadData();
                        }}
                      >
                        ${previousLabel}
                      </uui-button>
                      <span>${localizeTerm(this, "merchelloCommon_pageOf", "Page %0% of %1%", this._page, this._totalPages)}</span>
                      <uui-button
                        look="secondary"
                        label=${nextLabel}
                        ?disabled=${this._page >= this._totalPages}
                        @click=${() => {
                          this._page += 1;
                          void this._loadData();
                        }}
                      >
                        ${nextLabel}
                      </uui-button>
                    </div>
                  `
                : nothing}
            </uui-box>

            ${this._selected ? this._renderDetailPanel(this._selected) : nothing}
          </div>
        </div>
      </umb-body-layout>
    `;
  }

  private _renderDetailPanel(sub: SubscriptionDetailDto) {
    const statusName = normalizeSubscriptionStatus(sub.status);
    const isActionable = statusName !== "Cancelled" && statusName !== "Ended";
    const locale = getActiveBackofficeLocale(this);
    const pauseLabel = localizeTerm(this, "merchelloCommon_pause", "Pause");
    const resumeLabel = localizeTerm(this, "merchelloCommon_resume", "Resume");
    const cancelAtPeriodEndLabel = localizeTerm(this, "merchelloSubscriptions_cancelAtPeriodEnd", "Cancel at Period End");
    const cancelImmediatelyLabel = localizeTerm(this, "merchelloSubscriptions_cancelImmediately", "Cancel Immediately");

    return html`
      <uui-box headline=${localizeTerm(this, "merchelloSubscriptions_detailHeadline", "Subscription — %0%", sub.planName)}>
        <div class="detail-meta">
          <div><strong>${localizeTerm(this, "merchelloSubscriptions_colCustomer", "Customer")}:</strong> ${sub.customerName || sub.customerEmail} (${sub.customerEmail})</div>
          <div>
            <strong>${localizeTerm(this, "merchelloCommon_status", "Status")}:</strong>
            <uui-tag color=${getSubscriptionStatusColor(sub.status)}>${this._localizeSubscriptionStatus(sub.status, sub.statusLabel)}</uui-tag>
          </div>
          <div><strong>${localizeTerm(this, "merchelloSubscriptions_colCadence", "Cadence")}:</strong> ${formatSubscriptionCadence(sub.billingInterval, sub.billingIntervalCount)}</div>
          <div><strong>${localizeTerm(this, "merchelloCommon_amount", "Amount")}:</strong> ${formatCurrency(sub.amount, sub.currencyCode)} × ${sub.quantity}</div>
          <div><strong>${localizeTerm(this, "merchelloSubscriptions_provider", "Provider")}:</strong> ${sub.paymentProviderAlias} (<code>${sub.providerSubscriptionId}</code>)</div>
          ${sub.currentPeriodStart && sub.currentPeriodEnd
            ? html`
                <div>
                  <strong>${localizeTerm(this, "merchelloSubscriptions_currentPeriod", "Current Period")}:</strong>
                  ${new Date(sub.currentPeriodStart).toLocaleDateString(locale)} – ${new Date(sub.currentPeriodEnd).toLocaleDateString(locale)}
                </div>
              `
            : nothing}
          ${sub.cancellationReason
            ? html`<div><strong>${localizeTerm(this, "merchelloSubscriptions_cancellationReason", "Cancellation Reason")}:</strong> ${sub.cancellationReason}</div>`
            : nothing}
        </div>

        ${this._canWrite && isActionable
          ? html`
              <div class="detail-actions">
                <div class="qty-row">
                  <uui-input
                    type="number"
                    min="1"
                    label=${localizeTerm(this, "merchelloSubscriptions_seatQuantityLabel", "Seat quantity")}
                    .value=${this._editQuantity}
                    @input=${(e: Event) => (this._editQuantity = (e.target as HTMLInputElement).value)}
                  ></uui-input>
                  <uui-button
                    look="secondary"
                    label=${localizeTerm(this, "merchelloSubscriptions_updateQuantityLabel", "Update Quantity")}
                    ?disabled=${this._busyId === sub.id}
                    @click=${() => void this._handleUpdateQuantity()}
                  >
                    ${localizeTerm(this, "merchelloSubscriptions_updateSeats", "Update Seats")}
                  </uui-button>
                </div>
                <div class="row-actions">
                  ${statusName === "Active"
                    ? html`<uui-button look="secondary" label=${pauseLabel} ?disabled=${this._busyId === sub.id} @click=${() => void this._handlePause(sub.id)}>${pauseLabel}</uui-button>`
                    : nothing}
                  ${statusName === "Paused"
                    ? html`<uui-button look="primary" label=${resumeLabel} ?disabled=${this._busyId === sub.id} @click=${() => void this._handleResume(sub.id)}>${resumeLabel}</uui-button>`
                    : nothing}
                  <uui-button look="outline" color="danger" label=${cancelAtPeriodEndLabel} ?disabled=${this._busyId === sub.id} @click=${() => void this._handleCancel(sub, true)}>
                    ${cancelAtPeriodEndLabel}
                  </uui-button>
                  <uui-button look="secondary" color="danger" label=${localizeTerm(this, "merchelloSubscriptions_cancelNowLabel", "Cancel Now")} ?disabled=${this._busyId === sub.id} @click=${() => void this._handleCancel(sub, false)}>
                    ${cancelImmediatelyLabel}
                  </uui-button>
                </div>
              </div>
            `
          : nothing}

        <h4>${localizeTerm(this, "merchelloSubscriptions_renewalInvoicesHeadline", "Renewal Invoices (%0%)", sub.invoices?.length ?? 0)}</h4>
        ${!sub.invoices || sub.invoices.length === 0
          ? html`<p class="empty">${localizeTerm(this, "merchelloSubscriptions_noRenewalInvoices", "No renewal invoices recorded yet.")}</p>`
          : html`
              <ul class="invoice-list">
                ${sub.invoices.map(
                  (inv) => html`
                    <li>
                      <div>
                        <strong>${inv.invoiceNumber || inv.invoiceId}</strong>
                        ${inv.total != null ? html` — ${formatCurrency(inv.total, inv.currencyCode || sub.currencyCode)}` : nothing}
                      </div>
                      <small class="subtext">
                        ${new Date(inv.periodStart).toLocaleDateString(locale)} – ${new Date(inv.periodEnd).toLocaleDateString(locale)}
                        ${inv.providerInvoiceId ? ` • ${inv.providerInvoiceId}` : ""}
                      </small>
                    </li>
                  `,
                )}
              </ul>
            `}
      </uui-box>
    `;
  }

  private _renderMetrics(m: SubscriptionMetricsDto) {
    return html`
      <div class="kpi-grid">
        <uui-box>
          <div class="kpi-label">${localizeTerm(this, "merchelloStatus_active", "Active")}</div>
          <div class="kpi-value">${m.activeCount}</div>
        </uui-box>
        <uui-box>
          <div class="kpi-label">${localizeTerm(this, "merchelloStatus_trialing", "Trialing")}</div>
          <div class="kpi-value">${m.trialingCount}</div>
        </uui-box>
        <uui-box>
          <div class="kpi-label">${localizeTerm(this, "merchelloStatus_pastDue", "Past Due")}</div>
          <div class="kpi-value warn">${m.pastDueCount}</div>
        </uui-box>
        <uui-box>
          <div class="kpi-label">${localizeTerm(this, "merchelloStatus_paused", "Paused")}</div>
          <div class="kpi-value">${m.pausedCount}</div>
        </uui-box>
        <uui-box>
          <div class="kpi-label">${localizeTerm(this, "merchelloSubscriptions_estMrr", "Est. MRR")}</div>
          <div class="kpi-value">${formatCurrency(m.monthlyRecurringRevenueInStoreCurrency, m.storeCurrencyCode)}</div>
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
    .layout {
      display: grid;
      grid-template-columns: 1fr;
      gap: var(--uui-size-space-4);
    }
    @media (min-width: 1200px) {
      .layout {
        grid-template-columns: 1.5fr 1fr;
        align-items: start;
      }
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
    .error-banner {
      padding: var(--uui-size-space-3);
      margin-bottom: var(--uui-size-space-4);
      border-radius: var(--uui-border-radius);
      background: var(--uui-color-danger-standalone);
      color: var(--uui-color-danger-contrast);
    }
    .clickable {
      cursor: pointer;
    }
    .subtext {
      font-size: var(--uui-type-small-size);
      color: var(--uui-color-text-alt);
    }
    .row-actions {
      display: flex;
      gap: var(--uui-size-space-2);
      flex-wrap: wrap;
    }
    .detail-meta {
      display: flex;
      flex-direction: column;
      gap: 6px;
      margin-bottom: var(--uui-size-space-4);
    }
    .detail-actions {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-3);
      padding-top: var(--uui-size-space-3);
      border-top: 1px solid var(--uui-color-border);
      margin-bottom: var(--uui-size-space-4);
    }
    .qty-row {
      display: flex;
      gap: var(--uui-size-space-2);
      align-items: center;
    }
    .invoice-list {
      list-style: none;
      padding: 0;
      margin: 0;
      display: flex;
      flex-direction: column;
      gap: 8px;
    }
    .invoice-list li {
      padding: 8px;
      border: 1px solid var(--uui-color-border);
      border-radius: var(--uui-border-radius);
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
