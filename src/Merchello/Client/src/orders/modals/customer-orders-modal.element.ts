import { html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbModalBaseElement } from "@umbraco-cms/backoffice/modal";
import { UMB_MODAL_MANAGER_CONTEXT, type UmbModalManagerContext } from "@umbraco-cms/backoffice/modal";
import { UMB_NOTIFICATION_CONTEXT, type UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import { MerchelloApi } from "@api/merchello-api.js";
import { getCurrencyCode } from "@api/store-settings.js";
import type { OrderListItemDto } from "@orders/types/order.types.js";
import { COMPACT_ORDER_COLUMNS } from "@orders/types/order.types.js";
import type { OutstandingBalanceDto } from "@outstanding/types/outstanding.types.js";
import "@orders/components/order-table.element.js";
import type { OrderClickEventDetail } from "@orders/components/order-table.element.js";
import "@shared/components/merchello-empty-state.element.js";
import { navigateToOrderDetail, navigateToOutstandingList } from "@shared/utils/navigation.js";
import { formatCurrency } from "@shared/utils/formatting.js";
import type { CustomerSegmentBadgeDto } from "@customers/types/segment.types.js";
import type {
  CustomerOrdersModalData,
  CustomerOrdersModalValue,
} from "@orders/modals/customer-orders-modal.token.js";
import { MERCHELLO_GENERATE_STATEMENT_MODAL } from "@orders/modals/generate-statement-modal.token.js";
import { modalLayoutStyles } from "@shared/styles/modal-layout.styles.js";
import { localizeTerm } from "@localization/utils/localize.js";

@customElement("merchello-customer-orders-modal")
export class MerchelloCustomerOrdersModalElement extends UmbModalBaseElement<
  CustomerOrdersModalData,
  CustomerOrdersModalValue
> {
  #modalManager?: UmbModalManagerContext;
  #notificationContext?: UmbNotificationContext;

  constructor() {
    super();
    this.consumeContext(UMB_MODAL_MANAGER_CONTEXT, (context) => {
      this.#modalManager = context;
    });
    this.consumeContext(UMB_NOTIFICATION_CONTEXT, (context) => {
      this.#notificationContext = context;
    });
  }

  @state() private _orders: OrderListItemDto[] = [];
  @state() private _segments: CustomerSegmentBadgeDto[] = [];
  @state() private _outstandingBalance: OutstandingBalanceDto | null = null;
  @state() private _isLoading = true;
  @state() private _errorMessage: string | null = null;

  override connectedCallback(): void {
    super.connectedCallback();
    this._loadData();
  }

  private async _loadData(): Promise<void> {
    const email = this.data?.email;
    if (!email) {
      this._errorMessage = localizeTerm(
        this,
        "merchelloOrders_noCustomerEmailProvided",
        "No customer email provided",
      );
      this._isLoading = false;
      return;
    }

    this._isLoading = true;
    this._errorMessage = null;

    const hasAccountTerms = this.data?.hasAccountTerms;
    const customerId = this.data?.customerId;

    // Run all requests in parallel with proper typing
    const [ordersResult, segmentsResult, balanceResult] = await Promise.all([
      MerchelloApi.getCustomerOrders(email),
      MerchelloApi.getCustomerSegmentBadges(email),
      hasAccountTerms && customerId
        ? MerchelloApi.getCustomerOutstandingBalance(customerId)
        : Promise.resolve({ data: null, error: null }),
    ]);

    if (!this.isConnected) return;

    if (ordersResult.error) {
      this._errorMessage = ordersResult.error.message;
      this._isLoading = false;
      return;
    }

    this._orders = ordersResult.data ?? [];
    this._segments = segmentsResult.data ?? [];

    // Set outstanding balance if loaded
    if (balanceResult.data) {
      this._outstandingBalance = balanceResult.data;
    }

    this._isLoading = false;
  }

  private _handleOrderClick(e: CustomEvent<OrderClickEventDetail>): void {
    this.value = { navigatedToOrder: true };
    this.modalContext?.submit();
    // Navigate using SPA routing
    navigateToOrderDetail(e.detail.orderId);
  }

  private _handleOrderLinkClick(e: CustomEvent<OrderClickEventDetail>): void {
    e.preventDefault();
    this._handleOrderClick(e);
  }

  private _handleClose(): void {
    this.value = { navigatedToOrder: false };
    this.modalContext?.reject();
  }

  private _handleViewOutstanding(): void {
    this.value = { navigatedToOrder: false };
    this.modalContext?.submit();
    navigateToOutstandingList({
      customerId: this.data?.customerId,
      accountCustomersOnly: false,
    });
  }

  private async _handleGenerateStatement(): Promise<void> {
    const customerId = this.data?.customerId;
    if (!customerId) return;

    const modalContext = this.#modalManager?.open(this, MERCHELLO_GENERATE_STATEMENT_MODAL, {
      data: {
        customerId,
        customerName: this.data?.customerName ?? localizeTerm(this, "merchelloOrders_customer", "Customer"),
        currencyCode: this._outstandingBalance?.currencyCode ?? getCurrencyCode(),
      },
    });

    const result = await modalContext?.onSubmit().catch(() => undefined);
    if (!this.isConnected) return;

    if (result?.downloaded) {
      this.#notificationContext?.peek("positive", {
        data: {
          headline: localizeTerm(this, "merchelloOrders_statementGenerated", "Statement generated"),
          message: localizeTerm(
            this,
            "merchelloOrders_statementDownloadedMessage",
            "PDF statement downloaded for %0%.",
            this.data?.customerName ?? localizeTerm(this, "merchelloOrders_customerLowercase", "customer"),
          ),
        },
      });
    }
  }

  private _renderLoadingState(): unknown {
    return html`<div class="loading"><uui-loader></uui-loader></div>`;
  }

  private _renderErrorState(): unknown {
    const retryLabel = localizeTerm(this, "merchelloCommon_retry", "Retry");
    return html`
      <div class="error-message" role="alert">
        <uui-icon name="icon-alert"></uui-icon>
        <span>${this._errorMessage}</span>
        ${this.data?.email
          ? html`
              <uui-button look="secondary" compact label=${retryLabel} @click=${this._loadData}>
                ${retryLabel}
              </uui-button>
            `
          : nothing}
      </div>
    `;
  }

  private _renderEmptyState(): unknown {
    return html`
      <merchello-empty-state
        icon="icon-receipt-dollar"
        headline=${localizeTerm(this, "merchelloOrders_emptyHeadline", "No orders found")}
        message=${localizeTerm(this, "merchelloOrders_customerHasNoOrders", "This customer has no orders.")}>
      </merchello-empty-state>
    `;
  }

  private _renderOrdersTable(): unknown {
    return html`
      <merchello-order-table
        .orders=${this._orders}
        .columns=${COMPACT_ORDER_COLUMNS}
        @order-click=${this._handleOrderClick}
        @order-link-click=${this._handleOrderLinkClick}
      ></merchello-order-table>
    `;
  }

  private _getSegmentBadgeClass(segmentType: CustomerSegmentBadgeDto["segmentType"]): string {
    return segmentType === "Automated" ? "segment-badge--automated" : "segment-badge--manual";
  }

  private _renderSegmentBadges(): unknown {
    if (this._segments.length === 0) {
      return nothing;
    }

    const customerSegmentsLabel = localizeTerm(this, "merchelloOrders_customerSegments", "Customer segments");
    return html`
      <section class="segment-strip" aria-label=${customerSegmentsLabel}>
        <span class="segment-strip__label">
          <uui-icon name="icon-users"></uui-icon>
          ${customerSegmentsLabel}
        </span>
        <div class="segment-badges">
        ${this._segments.map(
          (segment) => html`
            <span
              class="segment-badge ${this._getSegmentBadgeClass(segment.segmentType)}"
            >
              ${segment.name}
            </span>
          `
        )}
        </div>
      </section>
    `;
  }

  private _renderAccountSummary(): unknown {
    if (!this.data?.hasAccountTerms || !this._outstandingBalance) {
      return nothing;
    }

    const balance = this._outstandingBalance;
    const hasOverdue = balance.overdueCount > 0;
    const viewOutstandingLabel = localizeTerm(
      this,
      "merchelloOrders_viewOutstandingInvoices",
      "View Outstanding Invoices",
    );
    const generateStatementLabel = localizeTerm(this, "merchelloOrders_generateStatement", "Generate Statement");

    return html`
      <div class="account-summary">
        <div class="account-summary__header">
          <uui-icon name="icon-wallet"></uui-icon>
          <span>${localizeTerm(this, "merchelloOrders_accountCustomer", "Account Customer")}</span>
        </div>
        <div class="account-summary__stats">
          <div class="account-stat">
            <span class="account-stat__label">${localizeTerm(this, "merchello_outstanding", "Outstanding")}</span>
            <span class="account-stat__value ${hasOverdue ? 'has-overdue' : ''}">
              ${formatCurrency(balance.totalOutstanding, balance.currencyCode)}
            </span>
            ${balance.invoiceCount > 0
              ? html`<span class="account-stat__detail">
                  ${balance.invoiceCount === 1
                    ? localizeTerm(this, "merchelloOrders_invoiceCountSingular", "%0% invoice", balance.invoiceCount)
                    : localizeTerm(this, "merchelloOrders_invoiceCountPlural", "%0% invoices", balance.invoiceCount)}
                </span>`
              : nothing}
          </div>
          ${hasOverdue
            ? html`
                <div class="account-stat account-stat--overdue">
                  <span class="account-stat__label">${localizeTerm(this, "merchelloStatus_overdue", "Overdue")}</span>
                  <span class="account-stat__value account-stat__value--danger">
                    ${formatCurrency(balance.totalOverdue, balance.currencyCode)}
                  </span>
                  <span class="account-stat__detail">
                    ${balance.overdueCount === 1
                      ? localizeTerm(this, "merchelloOrders_invoiceCountSingular", "%0% invoice", balance.overdueCount)
                      : localizeTerm(this, "merchelloOrders_invoiceCountPlural", "%0% invoices", balance.overdueCount)}
                  </span>
                </div>
              `
            : nothing}
          ${balance.creditLimit != null
            ? html`
                <div class="account-stat">
                  <span class="account-stat__label">${localizeTerm(this, "merchelloOrders_creditLimit", "Credit Limit")}</span>
                  <span class="account-stat__value">
                    ${formatCurrency(balance.creditLimit, balance.currencyCode)}
                  </span>
                  ${balance.availableCredit != null
                    ? html`<span class="account-stat__detail ${balance.creditLimitExceeded ? 'exceeded' : ''}">
                        ${balance.creditLimitExceeded
                          ? localizeTerm(this, "merchelloOrders_exceeded", "Exceeded")
                          : localizeTerm(
                              this,
                              "merchelloOrders_creditAvailable",
                              "%0% available",
                              formatCurrency(balance.availableCredit, balance.currencyCode),
                            )}
                      </span>`
                    : nothing}
                </div>
              `
            : nothing}
        </div>
        <div class="account-summary__actions">
          ${balance.invoiceCount > 0
            ? html`
                <uui-button
                  look="secondary"
                  label=${viewOutstandingLabel}
                  class="account-summary__action"
                  @click=${this._handleViewOutstanding}
                >
                  ${viewOutstandingLabel}
                  <uui-icon name="icon-arrow-right"></uui-icon>
                </uui-button>
              `
            : nothing}
          <uui-button
            look="secondary"
            label=${generateStatementLabel}
            class="account-summary__action"
            @click=${this._handleGenerateStatement}
          >
            <uui-icon name="icon-document"></uui-icon>
            ${generateStatementLabel}
          </uui-button>
        </div>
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
    if (this._orders.length === 0) {
      return this._renderEmptyState();
    }
    return this._renderOrdersTable();
  }

  override render() {
    const customerName = this.data?.customerName ?? localizeTerm(this, "merchelloOrders_customer", "Customer");
    const orderCount = this._orders.length;
    const closeLabel = localizeTerm(this, "merchelloCommon_close", "Close");

    return html`
      <umb-body-layout
        headline=${localizeTerm(this, "merchelloOrders_ordersForCustomerHeadline", "Orders for %0%", customerName)}
      >
        <div id="main">
          ${!this._isLoading ? this._renderSegmentBadges() : nothing}
          ${!this._isLoading ? this._renderAccountSummary() : nothing}
          ${!this._isLoading && !this._errorMessage && orderCount > 0
            ? html`
                <div class="summary">
                  ${orderCount === 1
                    ? localizeTerm(this, "merchelloOrders_ordersFoundSingular", "%0% order found", orderCount)
                    : localizeTerm(this, "merchelloOrders_ordersFoundPlural", "%0% orders found", orderCount)}
                </div>
              `
            : nothing}
          ${this._renderContent()}
        </div>

        <div slot="actions">
          <uui-button label=${closeLabel} look="secondary" @click=${this._handleClose}>
            ${closeLabel}
          </uui-button>
        </div>
      </umb-body-layout>
    `;
  }

  static override readonly styles = [
    modalLayoutStyles,
    css`
    :host {
      display: block;
    }

    .summary {
      font-size: 0.875rem;
      color: var(--uui-color-text-alt);
      margin-bottom: var(--uui-size-space-4);
    }

    .loading {
      display: flex;
      justify-content: center;
      padding: var(--uui-size-space-6);
    }

    .error-message {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
      padding: var(--uui-size-space-3);
      background: var(--uui-color-danger-standalone);
      color: var(--uui-color-danger-contrast);
      border-radius: var(--uui-border-radius);
    }

    .error-message span {
      flex: 1;
    }

    [slot="actions"] {
      display: flex;
      gap: var(--uui-size-space-2);
      justify-content: flex-end;
    }

    .segment-strip {
      display: flex;
      flex-wrap: wrap;
      align-items: center;
      gap: var(--uui-size-space-3);
      margin-bottom: var(--uui-size-space-4);
      padding: var(--uui-size-space-2) var(--uui-size-space-3);
      border: 1px solid var(--uui-color-border);
      border-radius: var(--uui-border-radius);
      background: var(--uui-color-surface-alt);
    }

    .segment-strip__label {
      display: inline-flex;
      align-items: center;
      gap: var(--uui-size-space-2);
      font-size: 0.7rem;
      font-weight: 700;
      letter-spacing: 0.06em;
      text-transform: uppercase;
      color: var(--uui-color-text-alt);
    }

    .segment-strip__label uui-icon {
      font-size: 0.875rem;
    }

    .segment-badges {
      display: flex;
      flex-wrap: wrap;
      gap: var(--uui-size-space-2);
    }

    .segment-badge {
      display: inline-flex;
      align-items: center;
      border: 1px solid transparent;
      border-radius: 999px;
      padding: 2px 10px;
      font-size: 0.75rem;
      font-weight: 600;
      line-height: 1.4;
    }

    .segment-badge--manual {
      background: var(--uui-color-surface);
      color: var(--uui-color-text);
      border-color: var(--uui-color-border);
    }

    .segment-badge--automated {
      background: var(--uui-color-positive-standalone);
      color: var(--uui-color-positive-contrast);
    }

    .account-summary {
      background: var(--uui-color-surface-alt);
      border: 1px solid var(--uui-color-border);
      border-radius: var(--uui-border-radius);
      padding: var(--uui-size-space-4);
      margin-bottom: var(--uui-size-space-4);
    }

    .account-summary__header {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
      font-weight: 600;
      font-size: 0.875rem;
      color: var(--uui-color-text);
      margin-bottom: var(--uui-size-space-3);
    }

    .account-summary__header uui-icon {
      color: var(--merchello-color-warning-status-background, #8a6500);
    }

    .account-summary__stats {
      display: flex;
      gap: var(--uui-size-space-6);
      flex-wrap: wrap;
    }

    .account-stat {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-1);
    }

    .account-stat__label {
      font-size: 0.75rem;
      color: var(--uui-color-text-alt);
      text-transform: uppercase;
      letter-spacing: 0.05em;
    }

    .account-stat__value {
      font-size: 1.125rem;
      font-weight: 600;
      color: var(--uui-color-text);
    }

    .account-stat__value.has-overdue {
      color: var(--merchello-color-warning-status-background, #8a6500);
    }

    .account-stat__value--danger {
      color: var(--uui-color-danger);
    }

    .account-stat__detail {
      font-size: 0.75rem;
      color: var(--uui-color-text-alt);
    }

    .account-stat__detail.exceeded {
      color: var(--uui-color-danger);
      font-weight: 600;
    }

    .account-summary__actions {
      display: flex;
      gap: var(--uui-size-space-2);
      margin-top: var(--uui-size-space-3);
    }

    .account-summary__action {
      flex: 1;
    }

    .account-summary__action uui-icon {
      margin-inline-start: var(--uui-size-space-2);
    }

    .account-summary__action uui-icon:first-child {
      margin-inline-start: 0;
      margin-inline-end: var(--uui-size-space-2);
    }
  `,
  ];
}

export default MerchelloCustomerOrdersModalElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-customer-orders-modal": MerchelloCustomerOrdersModalElement;
  }
}

