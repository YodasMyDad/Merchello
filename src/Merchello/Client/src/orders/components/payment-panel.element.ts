import { LitElement, html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state, property } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { UMB_MODAL_MANAGER_CONTEXT, UMB_CONFIRM_MODAL } from "@umbraco-cms/backoffice/modal";
import type { UmbModalManagerContext } from "@umbraco-cms/backoffice/modal";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import { MerchelloApi } from "@api/merchello-api.js";
import { formatCurrency, formatDateTime } from "@shared/utils/formatting.js";
import type { PaymentDto, PaymentStatusDto, PaymentRecordedDetail, RefundProcessedDetail } from "@orders/types/order.types.js";
import { PaymentCaptureStatus, PaymentType } from "@orders/types/order.types.js";
import { MERCHELLO_MANUAL_PAYMENT_MODAL } from "@orders/modals/manual-payment-modal.token.js";
import { MERCHELLO_REFUND_MODAL } from "@orders/modals/refund-modal.token.js";
import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import {
  getCurrentUserPermissions,
  hasPermission,
  subscribePermissions,
} from "@permissions/services/permissions.store.js";

@customElement("merchello-payment-panel")
export class MerchelloPaymentPanelElement extends UmbElementMixin(LitElement) {
  @property({ type: String }) invoiceId: string = "";
  @property({ type: Number }) refreshTrigger: number = 0;

  @state() private _payments: PaymentDto[] = [];
  @state() private _status: PaymentStatusDto | null = null;
  @state() private _isLoading: boolean = true;
  @state() private _errorMessage: string | null = null;
  @state() private _copiedTransactionId: string | null = null;
  @state() private _processingPaymentId: string | null = null;
  @state() private _capturingPaymentId: string | null = null;
  @state() private _captureAmountInput: string = "";
  @state() private _canWriteOrders: boolean = false;
  @state() private _canRefund: boolean = false;

  #modalManager?: UmbModalManagerContext;
  #notificationContext?: UmbNotificationContext;
  #isConnected = false;
  #loadedInvoiceId?: string;
  #loadRequestId = 0;
  #copyTimer?: ReturnType<typeof setTimeout>;
  #unsubscribePermissions?: () => void;

  constructor() {
    super();
    this.consumeContext(UMB_MODAL_MANAGER_CONTEXT, (context) => {
      this.#modalManager = context;
    });
    this.consumeContext(UMB_NOTIFICATION_CONTEXT, (context) => {
      this.#notificationContext = context;
    });
  }

  override connectedCallback(): void {
    super.connectedCallback();
    this.#isConnected = true;
    this._syncPermissions();
    this.#unsubscribePermissions = subscribePermissions(() => {
      this._syncPermissions();
    });
    void getCurrentUserPermissions().then(() => {
      if (this.#isConnected) {
        this._syncPermissions();
      }
    });
    if (this.invoiceId && this.#loadedInvoiceId !== this.invoiceId) {
      this.#loadedInvoiceId = this.invoiceId;
      void this._loadPayments();
    }
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    this.#isConnected = false;
    this.#loadedInvoiceId = undefined;
    this.#unsubscribePermissions?.();
    this.#unsubscribePermissions = undefined;
    if (this.#copyTimer) {
      clearTimeout(this.#copyTimer);
      this.#copyTimer = undefined;
    }
  }

  private _syncPermissions(): void {
    this._canWriteOrders = hasPermission(MERCHELLO_PERMISSIONS.ordersWrite);
    this._canRefund = hasPermission(MERCHELLO_PERMISSIONS.paymentsRefund);
  }

  override updated(changedProperties: Map<string, unknown>): void {
    if (changedProperties.has("invoiceId") && this.invoiceId && this.#loadedInvoiceId !== this.invoiceId) {
      this.#loadedInvoiceId = this.invoiceId;
      void this._loadPayments();
      return;
    }

    if (changedProperties.has("refreshTrigger") && this.invoiceId && changedProperties.get("refreshTrigger") !== undefined) {
      void this._loadPayments();
    }
  }

  public reload(): Promise<void> {
    return this._loadPayments();
  }

  private async _loadPayments(): Promise<void> {
    if (!this.invoiceId) return;

    const requestId = ++this.#loadRequestId;
    this._isLoading = true;
    this._errorMessage = null;

    try {
      const [paymentsResult, statusResult] = await Promise.all([
        MerchelloApi.getInvoicePayments(this.invoiceId),
        MerchelloApi.getPaymentStatus(this.invoiceId),
      ]);

      // Prevent state updates if component was disconnected or superseded during async operation
      if (!this.#isConnected || requestId !== this.#loadRequestId) return;

      if (paymentsResult.error) {
        this._errorMessage = paymentsResult.error.message;
        this._isLoading = false;
        return;
      }

      if (statusResult.error) {
        this._errorMessage = statusResult.error.message;
        this._isLoading = false;
        return;
      }

      this._payments = paymentsResult.data ?? [];
      this._status = statusResult.data ?? null;
    } catch (err) {
      // Prevent state updates if component was disconnected or superseded during async operation
      if (!this.#isConnected || requestId !== this.#loadRequestId) return;
      this._errorMessage = err instanceof Error ? err.message : "Failed to load payments";
    }

    if (this.#isConnected && requestId === this.#loadRequestId) {
      this._isLoading = false;
    }
  }

  private async _openManualPaymentModal(): Promise<void> {
    if (!this.#modalManager || !this._status) return;

    const modal = this.#modalManager.open(this, MERCHELLO_MANUAL_PAYMENT_MODAL, {
      data: {
        invoiceId: this.invoiceId,
        balanceDue: this._status.balanceDue,
        currencyCode: this._status.currencyCode,
        currencySymbol: this._status.currencySymbol,
        storeCurrencyCode: this._status.storeCurrencyCode,
        storeCurrencySymbol: this._status.storeCurrencySymbol,
        balanceDueInStoreCurrency: this._status.balanceDueInStoreCurrency,
      },
    });

    const result = await modal.onSubmit().catch(() => undefined);
    if (!this.#isConnected) return;
    if (result?.recorded) {
      await this._loadPayments();
      this.#notificationContext?.peek("positive", {
        data: { headline: "Payment Recorded", message: "Manual payment recorded successfully." },
      });
      this.dispatchEvent(new CustomEvent<PaymentRecordedDetail>("payment-recorded", {
        detail: { invoiceId: this.invoiceId },
        bubbles: true,
        composed: true
      }));
    }
  }

  private async _openRefundModal(payment: PaymentDto): Promise<void> {
    if (!this.#modalManager) return;

    // When overpaid, suggest the credit due amount (capped to this payment's refundable amount)
    // Skip partial suggestion for providers that only support full refunds
    const creditDue = this._status?.creditDue ?? 0;
    const isPartialRefund = creditDue > 0 && creditDue < payment.refundableAmount;
    const suggestedRefundAmount = creditDue > 0
      ? (isPartialRefund && payment.canRefundViaProvider && !payment.supportsPartialRefunds
          ? undefined
          : Math.min(creditDue, payment.refundableAmount))
      : undefined;

    const modal = this.#modalManager.open(this, MERCHELLO_REFUND_MODAL, {
      data: {
        payment,
        suggestedRefundAmount,
        storeCurrencyCode: this._status?.storeCurrencyCode,
        storeCurrencySymbol: this._status?.storeCurrencySymbol,
      },
    });

    const result = await modal.onSubmit().catch(() => undefined);
    if (!this.#isConnected) return;
    if (result?.refunded) {
      await this._loadPayments();
      this.#notificationContext?.peek("positive", {
        data: { headline: "Refund Processed", message: "Refund processed successfully." },
      });
      this.dispatchEvent(new CustomEvent<RefundProcessedDetail>("refund-processed", {
        detail: { invoiceId: this.invoiceId },
        bubbles: true,
        composed: true
      }));
    }
  }

  private async _copyTransactionId(transactionId: string): Promise<void> {
    try {
      if (navigator.clipboard?.writeText) {
        await navigator.clipboard.writeText(transactionId);
      } else {
        const textarea = document.createElement("textarea");
        textarea.value = transactionId;
        textarea.style.position = "fixed";
        textarea.style.opacity = "0";
        document.body.appendChild(textarea);
        textarea.select();
        document.execCommand("copy");
        document.body.removeChild(textarea);
      }
      if (!this.#isConnected) return;
      this._copiedTransactionId = transactionId;
      if (this.#copyTimer) clearTimeout(this.#copyTimer);
      this.#copyTimer = setTimeout(() => {
        if (this.#isConnected) this._copiedTransactionId = null;
      }, 2000);
    } catch {
      this.#notificationContext?.peek("warning", {
        data: { headline: "Copy Failed", message: "Unable to copy transaction ID to clipboard." },
      });
    }
  }

  private _startCapture(payment: PaymentDto): void {
    this._capturingPaymentId = payment.id;
    this._captureAmountInput = String(payment.authorizedAmount ?? payment.amount);
  }

  private _cancelCapture(): void {
    this._capturingPaymentId = null;
    this._captureAmountInput = "";
  }

  private async _confirmCapture(payment: PaymentDto, isManualCapture: boolean): Promise<void> {
    const parsedAmount = Number.parseFloat(this._captureAmountInput);
    const maxAmount = payment.authorizedAmount ?? payment.amount;
    if (!Number.isFinite(parsedAmount) || parsedAmount <= 0 || parsedAmount > maxAmount) {
      this.#notificationContext?.peek("warning", {
        data: {
          headline: "Invalid Capture Amount",
          message: `Enter an amount greater than 0 and up to ${formatCurrency(maxAmount, payment.currencyCode, payment.currencySymbol)}.`,
        },
      });
      return;
    }

    this._processingPaymentId = payment.id;
    const isFullCapture = Math.abs(parsedAmount - maxAmount) < 0.0001;
    const { error } = await MerchelloApi.capturePayment(payment.id, {
      amount: isFullCapture ? null : parsedAmount,
      isManualCapture,
    });
    if (!this.#isConnected) return;
    this._processingPaymentId = null;

    if (error) {
      this.#notificationContext?.peek("danger", {
        data: { headline: "Capture Failed", message: error.message },
      });
      return;
    }

    this._capturingPaymentId = null;
    this._captureAmountInput = "";
    await this._loadPayments();
    this.#notificationContext?.peek("positive", {
      data: {
        headline: "Payment Captured",
        message: `${formatCurrency(parsedAmount, payment.currencyCode, payment.currencySymbol)} captured successfully.`,
      },
    });
    this.dispatchEvent(new CustomEvent<PaymentRecordedDetail>("payment-recorded", {
      detail: { invoiceId: this.invoiceId },
      bubbles: true,
      composed: true,
    }));
  }

  private async _voidAuthorization(payment: PaymentDto): Promise<void> {
    if (!this.#modalManager) return;

    const modalContext = this.#modalManager.open(this, UMB_CONFIRM_MODAL, {
      data: {
        headline: "Void Payment Authorization",
        content: `Release the authorized hold of ${formatCurrency(payment.authorizedAmount ?? payment.amount, payment.currencyCode, payment.currencySymbol)}? Funds will not be captured and this cannot be undone.`,
        confirmLabel: "Void Authorization",
        color: "danger",
      },
    });

    try {
      await modalContext.onSubmit();
    } catch {
      return;
    }
    if (!this.#isConnected) return;

    this._processingPaymentId = payment.id;
    const { error } = await MerchelloApi.voidPayment(payment.id, {
      reason: "Voided from backoffice",
      isManualVoid: !payment.canCaptureViaProvider,
    });
    if (!this.#isConnected) return;
    this._processingPaymentId = null;

    if (error) {
      this.#notificationContext?.peek("danger", {
        data: { headline: "Void Failed", message: error.message },
      });
      return;
    }

    await this._loadPayments();
    this.#notificationContext?.peek("positive", {
      data: { headline: "Authorization Voided", message: "The payment authorization has been released." },
    });
    this.dispatchEvent(new CustomEvent<PaymentRecordedDetail>("payment-recorded", {
      detail: { invoiceId: this.invoiceId },
      bubbles: true,
      composed: true,
    }));
  }


  private _renderPayment(payment: PaymentDto): unknown {
    const isRefund = payment.paymentType === PaymentType.Refund ||
                     payment.paymentType === PaymentType.PartialRefund;
    const isAuthorized = !isRefund && payment.isPaymentSuccessful && payment.captureStatus === PaymentCaptureStatus.Authorized;
    const isVoided = !isRefund && payment.captureStatus === PaymentCaptureStatus.Voided;
    const isFailed = !payment.isPaymentSuccessful && !isVoided;
    const isBusy = this._processingPaymentId === payment.id;
    const isCapturingInline = this._capturingPaymentId === payment.id;
    const storeCurrencyCode = this._status?.storeCurrencyCode;
    const storeCurrencySymbol = this._status?.storeCurrencySymbol;
    const isMultiCurrency = Boolean(
      storeCurrencyCode &&
      payment.currencyCode &&
      payment.currencyCode.toUpperCase() !== storeCurrencyCode.toUpperCase()
    );
    const titleText = isRefund
      ? `${payment.paymentType === PaymentType.PartialRefund ? "Partial Refund" : "Full Refund"}${payment.paymentMethod ? ` (${payment.paymentMethod})` : ""}`
      : (payment.paymentMethod ?? "Payment");

    return html`
      <div class="payment-item ${isRefund ? 'refund' : ''} ${isFailed || isVoided ? 'failed' : ''} ${isAuthorized ? 'authorized-item' : ''} ${payment.isDisputed ? 'disputed-item' : ''}">
        <div class="payment-main">
          <div class="payment-info">
            <div class="payment-method">
              ${isRefund
                ? html`<uui-icon name="icon-undo"></uui-icon>`
                : html`<uui-icon name="icon-credit-card"></uui-icon>`}
              <span>${titleText}</span>
              ${payment.paymentProviderAlias
                ? html`<span class="provider-badge">${payment.paymentProviderAlias}</span>`
                : nothing}
              ${isAuthorized
                ? html`<span class="authorized-badge">${payment.captureStatusLabel ?? "Authorized"}</span>`
                : nothing}
              ${isVoided
                ? html`<span class="voided-badge">${payment.captureStatusLabel ?? "Voided"}</span>`
                : nothing}
              ${isFailed
                ? html`<span class="failed-badge">Failed</span>`
                : nothing}
              ${payment.isDisputed
                ? html`<span class="failed-badge">Disputed</span>`
                : payment.disputeStatus
                  ? html`<span class="provider-badge">Dispute: ${payment.disputeStatus}</span>`
                  : nothing}
            </div>
            <div class="payment-date">${formatDateTime(payment.dateCreated)}</div>
            ${payment.dateCapturedUtc && !isRefund && payment.authorizedAmount != null
              ? html`<div class="payment-date">
                  Captured ${formatDateTime(payment.dateCapturedUtc)}
                  (authorized ${formatCurrency(payment.authorizedAmount, payment.currencyCode, payment.currencySymbol)})
                </div>`
              : nothing}
            ${payment.isDisputed || payment.disputeReason
              ? html`<div class="dispute-detail">
                  Dispute (${payment.disputeStatus ?? "open"})${payment.disputeReason ? `: ${payment.disputeReason}` : ""}
                </div>`
              : nothing}
            ${payment.transactionId
              ? html`<div class="transaction-id-row">
                  <span class="transaction-id">ID: <code>${payment.transactionId}</code></span>
                  <uui-button
                    look="secondary"
                    compact
                    label=${this._copiedTransactionId === payment.transactionId ? "Copied transaction ID" : "Copy transaction ID"}
                    @click=${() => this._copyTransactionId(payment.transactionId!)}
                  >
                    <uui-icon name=${this._copiedTransactionId === payment.transactionId ? "icon-check" : "icon-documents"}></uui-icon>
                  </uui-button>
                </div>`
              : nothing}
            ${payment.settlementAmount != null && payment.settlementCurrencyCode
              ? html`<div class="settlement-info">
                  Settled: ${formatCurrency(Math.abs(payment.settlementAmount), payment.settlementCurrencyCode)}
                  ${payment.settlementExchangeRate != null
                    ? html` <span>(rate: ${payment.settlementExchangeRate}${payment.settlementExchangeRateSource ? `, ${payment.settlementExchangeRateSource}` : ""})</span>`
                    : nothing}
                </div>`
              : nothing}
            ${payment.riskScore != null
              ? html`<div class="risk-score ${payment.riskLevel ? `${payment.riskLevel}-risk` : 'minimal-risk'}">
                  Risk: ${payment.riskScore}%
                  ${payment.riskScoreSource ? html`<span class="risk-source">(${payment.riskScoreSource})</span>` : nothing}
                </div>`
              : nothing}
            ${payment.description
              ? html`<div class="payment-description">${payment.description}</div>`
              : nothing}
            ${payment.refundReason
              ? html`<div class="refund-reason">Reason: ${payment.refundReason}</div>`
              : nothing}
          </div>
          <div class="payment-amount-col">
            <div class="payment-amount ${isRefund ? 'negative' : ''} ${isFailed || isVoided ? 'failed-amount' : ''}">
              ${isRefund ? '-' : ''}${formatCurrency(Math.abs(payment.amount), payment.currencyCode, payment.currencySymbol)}
            </div>
            ${isMultiCurrency && payment.amountInStoreCurrency != null && storeCurrencyCode
              ? html`<div class="payment-store-equivalent">
                  ≈ ${isRefund ? '-' : ''}${formatCurrency(Math.abs(payment.amountInStoreCurrency), storeCurrencyCode, storeCurrencySymbol)}
                </div>`
              : nothing}
          </div>
          <div class="payment-actions">
            ${this._canWriteOrders && isAuthorized && !isCapturingInline
              ? html`
                  <uui-button
                    look="primary"
                    color="positive"
                    label="Capture payment"
                    ?disabled=${isBusy}
                    @click=${() => this._startCapture(payment)}
                  >
                    Capture
                  </uui-button>
                  <uui-button
                    look="secondary"
                    color="danger"
                    label="Void authorization"
                    ?disabled=${isBusy}
                    @click=${() => this._voidAuthorization(payment)}
                  >
                    Void
                  </uui-button>
                `
              : nothing}
            ${this._canRefund && !isRefund && payment.isPaymentSuccessful && payment.refundableAmount > 0
              ? html`
                  <uui-button
                    look="secondary"
                    label="Refund"
                    @click=${() => this._openRefundModal(payment)}
                  >
                    Refund
                  </uui-button>
                `
              : nothing}
          </div>
        </div>
        ${isAuthorized && isCapturingInline
          ? html`
              <div class="capture-inline-form">
                <div class="capture-inline-row">
                  <uui-input
                    type="number"
                    step="0.01"
                    min="0.01"
                    max=${String(payment.authorizedAmount ?? payment.amount)}
                    .value=${this._captureAmountInput}
                    @input=${(e: Event) => {
                      this._captureAmountInput = (e.target as HTMLInputElement).value;
                    }}
                    label="Capture amount"
                  ></uui-input>
                  <uui-button
                    look="secondary"
                    label="Cancel capture"
                    ?disabled=${isBusy}
                    @click=${this._cancelCapture}
                  >
                    Cancel
                  </uui-button>
                  ${payment.canCaptureViaProvider
                    ? html`
                        <uui-button
                          look="primary"
                          color="positive"
                          label="Confirm provider capture"
                          ?disabled=${isBusy}
                          @click=${() => this._confirmCapture(payment, false)}
                        >
                          ${isBusy ? "Capturing..." : "Capture via Provider"}
                        </uui-button>
                      `
                    : html`
                        <uui-button
                          look="primary"
                          color="positive"
                          label="Record manual capture"
                          ?disabled=${isBusy}
                          @click=${() => this._confirmCapture(payment, true)}
                        >
                          ${isBusy ? "Capturing..." : "Mark Captured"}
                        </uui-button>
                      `}
                </div>
                ${!payment.canCaptureViaProvider && payment.cannotCaptureViaProviderReason
                  ? html`<div class="payment-description">${payment.cannotCaptureViaProviderReason}</div>`
                  : nothing}
              </div>
            `
          : nothing}
        ${payment.refunds && payment.refunds.length > 0
          ? html`
              <div class="refunds-list">
                ${payment.refunds.map((refund) => this._renderPayment(refund))}
              </div>
            `
          : nothing}
      </div>
    `;
  }

  override render() {
    if (this._isLoading) {
      return html`
        <div class="loading" role="status" aria-label="Loading payments">
          <uui-loader></uui-loader>
        </div>
      `;
    }

    if (this._errorMessage) {
      return html`
        <div class="error" role="alert">
          <uui-icon name="icon-alert"></uui-icon>
          <span>${this._errorMessage}</span>
          <uui-button look="secondary" compact label="Retry loading payments" @click=${this._loadPayments}>
            Retry
          </uui-button>
        </div>
      `;
    }

    const status = this._status;
    const isMultiCurrencyStatus = Boolean(
      status?.storeCurrencyCode &&
      status?.currencyCode &&
      status.currencyCode.toUpperCase() !== status.storeCurrencyCode.toUpperCase()
    );

    return html`
      <div class="payment-panel">
        <!-- Payment Status Summary -->
        <div class="status-summary">
          <div class="status-header">
            <div class="status-badges">
              <span class="status-badge ${status?.statusCssClass ?? 'unpaid'}">
                ${status?.statusDisplay ?? "Unknown"}
              </span>
              ${status?.isCancelled
                ? html`<span class="status-badge refunded">Cancelled</span>`
                : nothing}
              ${status?.maxRiskScore != null
                ? html`<span class="risk-badge ${status.riskLevel ? `${status.riskLevel}-risk` : 'minimal-risk'}">
                    <uui-icon name="icon-alert"></uui-icon>
                    Risk: ${status.maxRiskScore}%${status.maxRiskScoreSource ? ` (${status.maxRiskScoreSource})` : ""}
                  </span>`
                : nothing}
            </div>
            ${this._canWriteOrders && status?.balanceStatusCssClass === 'underpaid' && !status.isCancelled
              ? html`
                <uui-button
                  look="primary"
                  color="positive"
                  label="Record Payment"
                  @click=${this._openManualPaymentModal}
                >
                    <uui-icon name="icon-add"></uui-icon>
                    Record Payment
                  </uui-button>
                `
              : nothing}
          </div>

          ${status != null && status.hasActiveDispute
            ? html`
                <div class="dispute-alert" role="alert">
                  <uui-icon name="icon-alert"></uui-icon>
                  <span>
                    An active payment dispute / chargeback is open on this invoice. Unshipped orders have been placed on hold pending review.
                  </span>
                </div>
              `
            : nothing}

          ${status != null && status.creditDue > 0
            ? (() => {
                const refundablePayment = this._payments.find(
                  (p) => p.paymentType === PaymentType.Payment && p.isPaymentSuccessful && p.refundableAmount > 0,
                );
                return html`
                  <div class="overpaid-alert" role="status">
                    <uui-icon name="icon-alert"></uui-icon>
                    <span class="overpaid-alert-text">
                      This invoice has been overpaid by ${formatCurrency(status.creditDue, status.currencyCode, status.currencySymbol)}${isMultiCurrencyStatus && status.creditDueInStoreCurrency != null
                        ? ` (≈ ${formatCurrency(status.creditDueInStoreCurrency, status.storeCurrencyCode, status.storeCurrencySymbol)})`
                        : ""}. A refund is recommended.
                    </span>
                    ${this._canRefund && refundablePayment
                      ? html`
                          <uui-button
                            look="primary"
                            color="warning"
                            compact
                            label="Issue Refund"
                            @click=${() => this._openRefundModal(refundablePayment)}
                          >
                            Issue Refund
                          </uui-button>
                        `
                      : nothing}
                  </div>
                `;
              })()
            : nothing}

          ${status
            ? (() => {
                const isMultiCurrency = Boolean(
                  status.storeCurrencyCode &&
                  status.currencyCode &&
                  status.currencyCode.toUpperCase() !== status.storeCurrencyCode.toUpperCase()
                );
                return html`
                <div class="status-details">
                  <div class="status-row">
                    <span>Invoice Total</span>
                    <span class="status-amount-stack">
                      <span>${formatCurrency(status.invoiceTotal, status.currencyCode, status.currencySymbol)}</span>
                      ${isMultiCurrency && status.invoiceTotalInStoreCurrency != null
                        ? html`<small class="status-store-equivalent">≈ ${formatCurrency(status.invoiceTotalInStoreCurrency, status.storeCurrencyCode, status.storeCurrencySymbol)}</small>`
                        : nothing}
                    </span>
                  </div>
                  <div class="status-row">
                    <span>Total Paid</span>
                    <span class="status-amount-stack">
                      <span class="positive">${formatCurrency(status.totalPaid, status.currencyCode, status.currencySymbol)}</span>
                      ${isMultiCurrency && status.totalPaidInStoreCurrency != null
                        ? html`<small class="status-store-equivalent">≈ ${formatCurrency(status.totalPaidInStoreCurrency, status.storeCurrencyCode, status.storeCurrencySymbol)}</small>`
                        : nothing}
                    </span>
                  </div>
                  ${(status.totalAuthorized ?? 0) > 0
                    ? html`
                        <div class="status-row">
                          <span>Total Authorized (Awaiting Capture)</span>
                          <span class="status-amount-stack">
                            <span class="warning">${formatCurrency(status.totalAuthorized ?? 0, status.currencyCode, status.currencySymbol)}</span>
                            ${isMultiCurrency && status.totalAuthorizedInStoreCurrency != null
                              ? html`<small class="status-store-equivalent">≈ ${formatCurrency(status.totalAuthorizedInStoreCurrency, status.storeCurrencyCode, status.storeCurrencySymbol)}</small>`
                              : nothing}
                          </span>
                        </div>
                      `
                    : nothing}
                  ${status.totalRefunded > 0
                    ? html`
                        <div class="status-row">
                          <span>Total Refunded</span>
                          <span class="status-amount-stack">
                            <span class="negative">-${formatCurrency(status.totalRefunded, status.currencyCode, status.currencySymbol)}</span>
                            ${isMultiCurrency && status.totalRefundedInStoreCurrency != null
                              ? html`<small class="status-store-equivalent">≈ -${formatCurrency(status.totalRefundedInStoreCurrency, status.storeCurrencyCode, status.storeCurrencySymbol)}</small>`
                              : nothing}
                          </span>
                        </div>
                      `
                    : nothing}
                  ${status.creditDue > 0
                    ? html`
                        <div class="status-row total overpaid">
                          <span>${status.balanceStatusLabel}</span>
                          <span class="status-amount-stack">
                            <span class="warning">${formatCurrency(status.creditDue, status.currencyCode, status.currencySymbol)}</span>
                            ${isMultiCurrency && status.creditDueInStoreCurrency != null
                              ? html`<small class="status-store-equivalent">≈ ${formatCurrency(status.creditDueInStoreCurrency, status.storeCurrencyCode, status.storeCurrencySymbol)}</small>`
                              : nothing}
                          </span>
                        </div>
                      `
                    : html`
                        <div class="status-row total">
                          <span>${status.balanceStatusLabel || 'Balance Due'}</span>
                          <span class="status-amount-stack">
                            <span class="${status.balanceStatusCssClass === 'underpaid' ? 'negative' : ''}">
                              ${formatCurrency(status.balanceDue, status.currencyCode, status.currencySymbol)}
                            </span>
                            ${isMultiCurrency && status.balanceDueInStoreCurrency != null
                              ? html`<small class="status-store-equivalent">≈ ${formatCurrency(status.balanceDueInStoreCurrency, status.storeCurrencyCode, status.storeCurrencySymbol)}</small>`
                              : nothing}
                          </span>
                        </div>
                      `}
                </div>
              `;
              })()
            : nothing}
        </div>

        <!-- Payments List -->
        <div class="payments-section">
          <h3>Payment History</h3>
          ${this._payments.length === 0
            ? html`<p class="no-payments">No payments recorded yet.</p>`
            : html`
                <div class="payments-list">
                  ${this._payments.map((payment) => this._renderPayment(payment))}
                </div>
              `}
        </div>
      </div>
    `;
  }

  static override readonly styles = css`
    :host {
      display: block;
    }

    .loading {
      display: flex;
      justify-content: center;
      padding: var(--uui-size-layout-1);
    }

    .error {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
      padding: var(--uui-size-space-4);
      background: var(--uui-color-danger-standalone);
      color: var(--uui-color-danger-contrast);
      border-radius: var(--uui-border-radius);
    }

    .payment-panel {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-5);
    }

    .status-summary {
      background: var(--uui-color-surface);
      border: 1px solid var(--uui-color-border);
      border-radius: var(--uui-border-radius);
      padding: var(--uui-size-space-4);
    }

    .status-header {
      display: flex;
      justify-content: space-between;
      align-items: center;
      margin-bottom: var(--uui-size-space-4);
    }

    .status-badges {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
    }

    .status-badge {
      display: inline-block;
      padding: 4px 12px;
      border-radius: 12px;
      font-size: 0.875rem;
      font-weight: 500;
    }

    .status-badge.paid {
      background: var(--uui-color-positive-standalone);
      color: var(--uui-color-positive-contrast);
    }

    .status-badge.partial {
      background: var(--merchello-color-warning-status-background, #8a6500);
      color: #fff;
    }

    .status-badge.unpaid {
      background: var(--uui-color-danger-standalone);
      color: var(--uui-color-danger-contrast);
    }

    .status-badge.awaiting,
    .status-badge.authorized {
      background: var(--merchello-color-warning-status-background, #8a6500);
      color: #fff;
    }

    .status-badge.refunded {
      background: var(--uui-color-surface-alt);
      color: var(--uui-color-text);
    }

    .status-details {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-2);
    }

    .status-row {
      display: flex;
      justify-content: space-between;
      font-size: 0.875rem;
    }

    .status-row.total {
      padding-top: var(--uui-size-space-2);
      border-top: 1px solid var(--uui-color-border);
      font-weight: 600;
    }

    .positive {
      color: var(--uui-color-positive);
    }

    .negative {
      color: var(--uui-color-danger);
    }

    .warning {
      color: var(--merchello-color-warning-status-background, #8a6500);
    }

    .overpaid-alert {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
      padding: var(--uui-size-space-3);
      background: color-mix(in srgb, var(--uui-color-warning) 14%, var(--uui-color-surface));
      color: var(--uui-color-text);
      border: 1px solid var(--merchello-color-warning-status-background, #8a6500);
      border-left: 4px solid var(--merchello-color-warning-status-background, #8a6500);
      border-radius: var(--uui-border-radius);
      margin-bottom: var(--uui-size-space-3);
      font-size: 0.875rem;
    }

    .overpaid-alert uui-icon {
      color: var(--merchello-color-warning-status-background, #8a6500);
      flex-shrink: 0;
    }

    .status-row.overpaid {
      color: var(--merchello-color-warning-status-background, #8a6500);
    }

    .payments-section h3 {
      margin: 0 0 var(--uui-size-space-3) 0;
      font-size: 1rem;
      font-weight: 600;
    }

    .no-payments {
      color: var(--uui-color-text-alt);
      font-style: italic;
    }

    .payments-list {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-3);
    }

    .payment-item {
      background: var(--uui-color-surface);
      border: 1px solid var(--uui-color-border);
      border-radius: var(--uui-border-radius);
      padding: var(--uui-size-space-3);
    }

    .payment-item.refund {
      background: var(--uui-color-surface-alt);
      border-left: 3px solid var(--merchello-color-warning-status-background, #8a6500);
    }

    .payment-item.failed {
      background: var(--uui-color-surface-alt);
      border-left: 3px solid var(--uui-color-danger);
      opacity: 0.85;
    }

    .payment-item.authorized-item {
      border-left: 3px solid var(--merchello-color-warning-status-background, #8a6500);
    }

    .payment-item.disputed-item {
      border-left: 3px solid var(--uui-color-danger);
    }

    .authorized-badge {
      font-size: 0.7rem;
      font-weight: 600;
      padding: 1px 6px;
      border-radius: 8px;
      background: var(--merchello-color-warning-status-background, #8a6500);
      color: #fff;
    }

    .voided-badge {
      font-size: 0.7rem;
      font-weight: 600;
      padding: 1px 6px;
      border-radius: 8px;
      background: var(--uui-color-surface-alt);
      color: var(--uui-color-text-alt);
    }

    .dispute-alert {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
      padding: var(--uui-size-space-3);
      background: color-mix(in srgb, var(--uui-color-danger) 12%, var(--uui-color-surface));
      color: var(--uui-color-text);
      border: 1px solid var(--uui-color-danger);
      border-left: 4px solid var(--uui-color-danger);
      border-radius: var(--uui-border-radius);
      margin-bottom: var(--uui-size-space-3);
      font-size: 0.875rem;
    }

    .dispute-alert uui-icon {
      color: var(--uui-color-danger);
      flex-shrink: 0;
    }

    .dispute-detail {
      font-size: 0.75rem;
      font-weight: 600;
      color: var(--uui-color-danger);
    }

    .payment-actions {
      display: flex;
      gap: var(--uui-size-space-2);
      flex-wrap: wrap;
      justify-content: flex-end;
    }

    .capture-inline-form {
      margin-top: var(--uui-size-space-3);
      padding-top: var(--uui-size-space-3);
      border-top: 1px solid var(--uui-color-divider);
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-2);
    }

    .capture-inline-row {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
      flex-wrap: wrap;
    }

    .capture-inline-row uui-input {
      width: 140px;
    }

    .failed-badge {
      font-size: 0.7rem;
      font-weight: 600;
      padding: 1px 6px;
      border-radius: 8px;
      background: var(--uui-color-danger-standalone);
      color: var(--uui-color-danger-contrast);
    }

    .failed-amount {
      text-decoration: line-through;
      color: var(--uui-color-text-alt);
    }

    .transaction-id-row {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-1);
      flex-wrap: wrap;
    }

    .transaction-id code {
      font-family: monospace;
      word-break: break-all;
    }

    .payment-main {
      display: grid;
      grid-template-columns: 1fr auto auto;
      gap: var(--uui-size-space-3);
      align-items: start;
    }

    .overpaid-alert-text {
      flex: 1;
    }

    @media (max-width: 900px) {
      .payment-main {
        grid-template-columns: 1fr;
      }

      .payment-amount-col {
        align-items: flex-start;
      }
    }

    .payment-info {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-1);
    }

    .payment-method {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
      font-weight: 500;
    }

    .provider-badge {
      font-size: 0.75rem;
      padding: 1px 6px;
      background: var(--uui-color-surface-alt);
      border-radius: 8px;
      color: var(--uui-color-text-alt);
    }

    .payment-date,
    .transaction-id,
    .payment-description,
    .refund-reason {
      font-size: 0.75rem;
      color: var(--uui-color-text-alt);
    }

    .refund-reason {
      font-style: italic;
    }

    .risk-badge {
      display: inline-flex;
      align-items: center;
      gap: var(--uui-size-space-1);
      padding: 4px 10px;
      border-radius: 12px;
      font-size: 0.75rem;
      font-weight: 500;
    }

    .risk-score {
      display: inline-flex;
      align-items: center;
      align-self: flex-start;
      gap: var(--uui-size-space-1);
      font-size: 0.75rem;
      padding: 2px 8px;
      border-radius: 8px;
    }

    .risk-source {
      opacity: 0.7;
    }

    .high-risk {
      background: var(--uui-color-danger-standalone);
      color: var(--uui-color-danger-contrast);
    }

    .medium-risk {
      background: var(--merchello-color-warning-status-background, #8a6500);
      color: #fff;
    }

    .low-risk {
      background: var(--uui-color-default-standalone);
      color: var(--uui-color-default-contrast);
    }

    .minimal-risk {
      background: var(--uui-color-positive-standalone);
      color: var(--uui-color-positive-contrast);
    }

    .payment-amount {
      font-weight: 600;
      font-size: 1rem;
    }

    .payment-amount-col {
      display: flex;
      flex-direction: column;
      align-items: flex-end;
      gap: 2px;
    }

    .payment-store-equivalent,
    .status-store-equivalent,
    .settlement-info {
      font-size: 0.75rem;
      font-weight: 400;
      color: var(--uui-color-text-alt);
    }

    .status-amount-stack {
      display: flex;
      flex-direction: column;
      align-items: flex-end;
    }

    .payment-amount.negative {
      color: var(--uui-color-danger);
    }

    .refunds-list {
      margin-top: var(--uui-size-space-3);
      padding-left: var(--uui-size-space-4);
      border-left: 2px solid var(--uui-color-border);
    }

    .refunds-list .payment-item {
      margin-bottom: var(--uui-size-space-2);
    }

    .refunds-list .payment-item:last-child {
      margin-bottom: 0;
    }
  `;
}

export default MerchelloPaymentPanelElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-payment-panel": MerchelloPaymentPanelElement;
  }
}
