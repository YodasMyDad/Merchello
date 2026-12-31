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
import { InvoicePaymentStatus, PaymentCaptureStatus, PaymentType } from "@orders/types/order.types.js";
import {
  MERCHELLO_MANUAL_PAYMENT_MODAL,
  type ManualPaymentModalValue,
  type ManualPaymentResponse,
} from "@orders/modals/manual-payment-modal.token.js";
import {
  MERCHELLO_REFUND_MODAL,
  type RefundModalValue,
  type RefundResponse,
} from "@orders/modals/refund-modal.token.js";
import {
  MERCHELLO_RESOLVE_DISPUTE_MODAL,
  type ResolveDisputeModalValue,
  type ResolveDisputeResponse,
} from "@orders/modals/resolve-dispute-modal.token.js";
import { MerchelloFollowedModalController } from "@orders/utils/followed-modal.controller.js";
import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import {
  getCurrentUserPermissions,
  hasPermission,
  subscribePermissions,
} from "@permissions/services/permissions.store.js";
import { localizeStatusLabel, localizeTerm } from "@localization/utils/localize.js";
import { localizeBalanceStatusLabel } from "@orders/utils/order-localization.js";
import { formatDisputeReason, formatDisputeStatus } from "@orders/utils/dispute-labels.utils.js";
import { getSuggestedCaptureAmount, isWholeCapture } from "@orders/utils/capture-amount.utils.js";

@customElement("merchello-payment-panel")
export class MerchelloPaymentPanelElement extends UmbElementMixin(LitElement) {
  @property({ type: String }) invoiceId: string = "";
  @property({ type: Number }) refreshTrigger: number = 0;
  /** Those of the page, which stays open when staff leave the tab with this panel. */
  @property({ attribute: false }) dialogs = new MerchelloFollowedModalController(this);

  @state() private _payments: PaymentDto[] = [];
  @state() private _status: PaymentStatusDto | null = null;
  @state() private _isLoading: boolean = true;
  @state() private _errorMessage: string | null = null;
  @state() private _copiedTransactionId: string | null = null;
  @state() private _processingPaymentId: string | null = null;
  @state() private _capturingPaymentId: string | null = null;
  @state() private _captureAmountInput: string = "";
  /** The payment whose capture at the provider failed or gave no clear answer. */
  @state() private _failedCapturePaymentId: string | null = null;
  @state() private _canWriteOrders: boolean = false;
  @state() private _canRefund: boolean = false;

  #modalManager?: UmbModalManagerContext;
  #notificationContext?: UmbNotificationContext;
  #isConnected = false;
  #loadedInvoiceId?: string;
  #loadRequestId = 0;
  #copyTimer?: ReturnType<typeof setTimeout>;
  #unsubscribePermissions?: () => void;
  #captureIdempotencyKey: string | null = null;
  #captureIdempotencyFingerprint: string | null = null;

  constructor() {
    super();
    this.consumeContext(UMB_MODAL_MANAGER_CONTEXT, (context) => {
      this.#modalManager = context;
    });
    this.consumeContext(UMB_NOTIFICATION_CONTEXT, (context) => {
      // Kept when this panel is removed: the answer to a request can come later
      this.#notificationContext = context ?? this.#notificationContext;
    });
  }

  override connectedCallback(): void {
    super.connectedCallback();
    this.#isConnected = true;
    this.dialogs.join(this);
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
    this.dialogs.leave(this);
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
    if (!this.invoiceId || !this.#isConnected) return;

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
      this._errorMessage =
        err instanceof Error
          ? err.message
          : localizeTerm(this, "merchelloOrders_failedToLoadPayments", "Failed to load payments");
    }

    if (this.#isConnected && requestId === this.#loadRequestId) {
      this._isLoading = false;
    }
  }

  private async _openManualPaymentModal(): Promise<void> {
    const status = this._status;
    if (!status) return;

    const followed = await this.dialogs.open<ManualPaymentModalValue, ManualPaymentResponse>((onRequest) =>
      this.#modalManager
        ?.open(this, MERCHELLO_MANUAL_PAYMENT_MODAL, {
          data: {
            invoiceId: this.invoiceId,
            balanceDue: status.balanceDue,
            currencyCode: status.currencyCode,
            currencySymbol: status.currencySymbol,
            storeCurrencyCode: status.storeCurrencyCode,
            storeCurrencySymbol: status.storeCurrencySymbol,
            balanceDueInStoreCurrency: status.balanceDueInStoreCurrency,
            onRequest,
          },
        })
        .onSubmit(),
    );
    if (!this.dialogs.isPageOpen || !followed?.response) return;

    await this._loadPayments();
    if (followed.response.error) {
      if (followed.isAnswerUnseen) this._notifyError(followed.response.error.message);
    } else {
      this.#notificationContext?.peek("positive", {
        data: {
          headline: localizeTerm(this, "merchelloOrders_paymentRecorded", "Payment Recorded"),
          message: localizeTerm(
            this,
            "merchelloOrders_manualPaymentRecordedMessage",
            "Manual payment recorded successfully.",
          ),
        },
      });
    }
    this.dispatchEvent(new CustomEvent<PaymentRecordedDetail>("payment-recorded", {
      detail: { invoiceId: this.invoiceId },
      bubbles: true,
      composed: true
    }));
  }

  /** An answer that staff could not see, because the dialog was closed before it came. */
  private _notifyError(message: string): void {
    this.#notificationContext?.peek("danger", {
      data: { headline: localizeTerm(this, "merchelloStatus_error", "Error"), message },
    });
  }

  private async _openResolveDisputeModal(
    payment: PaymentDto,
    isReversingLostChargeback: boolean,
  ): Promise<void> {
    const followed = await this.dialogs.open<ResolveDisputeModalValue, ResolveDisputeResponse>((onRequest) =>
      this.#modalManager
        ?.open(this, MERCHELLO_RESOLVE_DISPUTE_MODAL, { data: { payment, isReversingLostChargeback, onRequest } })
        .onSubmit(),
    );
    if (!this.dialogs.isPageOpen || !followed?.response) return;

    const { data, error, outcome } = followed.response;
    await this._loadPayments();
    if (error) {
      if (followed.isAnswerUnseen) this._notifyError(error.message);
    } else {
      const message =
        outcome === "lost"
          ? localizeTerm(
              this,
              "merchelloOrders_disputeResolvedLostMessage",
              "The dispute has been marked as lost and the chargeback has been recorded.",
            )
          : localizeTerm(
              this,
              "merchelloOrders_disputeResolvedWonMessage",
              "The dispute has been marked as won.",
            );
      const stillOpen = localizeTerm(
        this,
        "merchelloOrders_disputeAnotherOpen",
        "Another dispute of this payment is still open.",
      );
      this.#notificationContext?.peek("positive", {
        data: {
          headline: localizeTerm(this, "merchelloOrders_disputeResolvedHeadline", "Dispute Updated"),
          message: data?.isDisputed ? `${message} ${stillOpen}` : message,
        },
      });
    }
    this.dispatchEvent(new CustomEvent<PaymentRecordedDetail>("payment-recorded", {
      detail: { invoiceId: this.invoiceId },
      bubbles: true,
      composed: true,
    }));
  }

  private async _openRefundModal(payment: PaymentDto): Promise<void> {
    // When overpaid, suggest the credit due amount (capped to this payment's refundable amount)
    // Skip partial suggestion for providers that only support full refunds
    const creditDue = this._status?.creditDue ?? 0;
    const isPartialRefund = creditDue > 0 && creditDue < payment.refundableAmount;
    const suggestedRefundAmount = creditDue > 0
      ? (isPartialRefund && payment.canRefundViaProvider && !payment.supportsPartialRefunds
          ? undefined
          : Math.min(creditDue, payment.refundableAmount))
      : undefined;

    const followed = await this.dialogs.open<RefundModalValue, RefundResponse>((onRequest) =>
      this.#modalManager
        ?.open(this, MERCHELLO_REFUND_MODAL, {
          data: {
            payment,
            suggestedRefundAmount,
            storeCurrencyCode: this._status?.storeCurrencyCode,
            storeCurrencySymbol: this._status?.storeCurrencySymbol,
            onRequest,
          },
        })
        .onSubmit(),
    );
    if (!this.dialogs.isPageOpen || !followed?.response) return;

    // Every answer can have changed the payment: also a refund without a clear answer, and what staff said about one
    const { error, isRefunded } = followed.response;
    await this._loadPayments();
    if (isRefunded) {
      this.#notificationContext?.peek("positive", {
        data: {
          headline: localizeTerm(this, "merchelloOrders_refundProcessed", "Refund Processed"),
          message: localizeTerm(this, "merchelloOrders_refundProcessedMessage", "Refund processed successfully."),
        },
      });
    } else if (error && followed.isAnswerUnseen) {
      this._notifyError(error.message);
    }
    this.dispatchEvent(new CustomEvent<RefundProcessedDetail>("refund-processed", {
      detail: { invoiceId: this.invoiceId },
      bubbles: true,
      composed: true
    }));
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
        data: {
          headline: localizeTerm(this, "merchelloOrders_copyFailed", "Copy failed"),
          message: localizeTerm(
            this,
            "merchelloOrders_unableToCopyTransactionId",
            "Unable to copy transaction ID to clipboard.",
          ),
        },
      });
    }
  }

  private _startCapture(payment: PaymentDto): void {
    this._capturingPaymentId = payment.id;
    this._captureAmountInput = String(getSuggestedCaptureAmount(payment, this._status));
    this._failedCapturePaymentId = null;
    this.#captureIdempotencyKey = null;
    this.#captureIdempotencyFingerprint = null;
  }

  private _cancelCapture(): void {
    this._capturingPaymentId = null;
    this._captureAmountInput = "";
    this.#captureIdempotencyKey = null;
    this.#captureIdempotencyFingerprint = null;
  }

  private _getOrCreateCaptureIdempotencyKey(paymentId: string, amount: number | null, isManualCapture: boolean): string {
    const fingerprint = `${paymentId}|${amount ?? "full"}|${isManualCapture ? "manual" : "provider"}`;
    if (this.#captureIdempotencyKey && this.#captureIdempotencyFingerprint === fingerprint) {
      return this.#captureIdempotencyKey;
    }
    const generated =
      typeof crypto !== "undefined" && typeof crypto.randomUUID === "function"
        ? `capture-${crypto.randomUUID()}`
        : `capture-${Date.now()}-${Math.random().toString(36).slice(2, 12)}`;
    this.#captureIdempotencyKey = generated;
    this.#captureIdempotencyFingerprint = fingerprint;
    return generated;
  }

  private async _confirmCapture(payment: PaymentDto, isManualCapture: boolean): Promise<void> {
    if (this._processingPaymentId !== null) return;
    const parsedAmount = Number.parseFloat(this._captureAmountInput);
    const maxAmount = payment.authorizedAmount ?? payment.amount;
    if (!Number.isFinite(parsedAmount) || parsedAmount <= 0 || parsedAmount > maxAmount) {
      this.#notificationContext?.peek("warning", {
        data: {
          headline: localizeTerm(this, "merchelloOrders_invalidCaptureAmount", "Invalid Capture Amount"),
          message: localizeTerm(
            this,
            "merchelloOrders_invalidCaptureAmountMessage",
            "Enter an amount greater than 0 and up to %0%.",
            formatCurrency(maxAmount, payment.currencyCode, payment.currencySymbol),
          ),
        },
      });
      return;
    }

    const captureAmount = isWholeCapture(parsedAmount, payment, this._status) ? null : parsedAmount;
    const idempotencyKey = this._getOrCreateCaptureIdempotencyKey(payment.id, captureAmount, isManualCapture);

    this._processingPaymentId = payment.id;
    let captured: PaymentDto | undefined;
    try {
      const { data, error } = await MerchelloApi.capturePayment(payment.id, {
        amount: captureAmount,
        isManualCapture,
        idempotencyKey,
      });
      if (!this.dialogs.isPageOpen) return;

      if (error) {
        this.#notificationContext?.peek("danger", {
          data: { headline: localizeTerm(this, "merchelloOrders_captureFailed", "Capture Failed"), message: error.message },
        });
        this._failedCapturePaymentId = isManualCapture ? null : payment.id;
        return;
      }

      captured = data;
      this._capturingPaymentId = null;
      this._failedCapturePaymentId = null;
      this._captureAmountInput = "";
      this.#captureIdempotencyKey = null;
      this.#captureIdempotencyFingerprint = null;
    } finally {
      this._processingPaymentId = null;
    }

    if (!captured) return;
    await this._loadPayments();
    if (captured.captureStatus === PaymentCaptureStatus.Authorized) {
      this.#notificationContext?.peek("warning", {
        data: {
          headline: localizeTerm(this, "merchelloOrders_capturePending", "Capture Pending"),
          message: localizeTerm(
            this,
            "merchelloOrders_capturePendingMessage",
            "The payment provider has accepted the capture and still has to confirm it.",
          ),
        },
      });
    } else {
      this.#notificationContext?.peek("positive", {
        data: {
          headline: localizeTerm(this, "merchelloOrders_paymentCaptured", "Payment Captured"),
          message: localizeTerm(
            this,
            "merchelloOrders_paymentCapturedMessage",
            "%0% captured successfully.",
            formatCurrency(captured.amount, payment.currencyCode, payment.currencySymbol),
          ),
        },
      });
    }
    this.dispatchEvent(new CustomEvent<PaymentRecordedDetail>("payment-recorded", {
      detail: { invoiceId: this.invoiceId },
      bubbles: true,
      composed: true,
    }));
  }

  private async _voidAuthorization(payment: PaymentDto): Promise<void> {
    if (this._processingPaymentId !== null || !this.#modalManager) return;

    const modalContext = this.#modalManager.open(this, UMB_CONFIRM_MODAL, {
      data: {
        headline: localizeTerm(this, "merchelloOrders_voidAuthorisationHeadline", "Void Payment Authorisation"),
        content: localizeTerm(
          this,
          "merchelloOrders_voidAuthorisationConfirm",
          "Release the authorised hold of %0%? Funds will not be captured and this cannot be undone.",
          formatCurrency(payment.authorizedAmount ?? payment.amount, payment.currencyCode, payment.currencySymbol),
        ),
        confirmLabel: localizeTerm(this, "merchelloOrders_voidAuthorisationConfirmButton", "Void Authorisation"),
        color: "danger",
      },
    });

    try {
      await modalContext.onSubmit();
    } catch {
      return;
    }
    if (!this.#isConnected || this._processingPaymentId !== null) return;

    const failure = await this._sendVoid(payment, !payment.canCaptureViaProvider);
    if (failure === null) return;
    if (failure && (!payment.canCaptureViaProvider || !(await this._retryVoidManually(payment, failure)))) return;
    await this._loadPayments();
    this.#notificationContext?.peek("positive", {
      data: {
        headline: localizeTerm(this, "merchelloOrders_authorisationVoided", "Authorisation Voided"),
        message: localizeTerm(
          this,
          "merchelloOrders_authorisationVoidedMessage",
          "The payment authorisation has been released.",
        ),
      },
    });
    this.dispatchEvent(new CustomEvent<PaymentRecordedDetail>("payment-recorded", {
      detail: { invoiceId: this.invoiceId },
      bubbles: true,
      composed: true,
    }));
  }


  /** Returns null when the page was closed meanwhile, "" on success, or why it failed. */
  private async _sendVoid(payment: PaymentDto, isManualVoid: boolean): Promise<string | null> {
    this._processingPaymentId = payment.id;
    try {
      const { error } = await MerchelloApi.voidPayment(payment.id, { reason: "Voided from backoffice", isManualVoid });
      if (!this.dialogs.isPageOpen) return null;
      if (!error) return "";
      this.#notificationContext?.peek("danger", {
        data: { headline: localizeTerm(this, "merchelloOrders_voidFailed", "Void Failed"), message: error.message },
      });
      return error.message;
    } finally {
      this._processingPaymentId = null;
    }
  }

  /** Staff who have released the money at the payment provider can still close the authorisation here. */
  private async _retryVoidManually(payment: PaymentDto, failure: string): Promise<boolean> {
    if (!this.#isConnected) return false;
    const modalContext = this.#modalManager?.open(this, UMB_CONFIRM_MODAL, {
      data: {
        headline: localizeTerm(this, "merchelloOrders_voidFailed", "Void Failed"),
        content: `${failure} ${localizeTerm(
          this,
          "merchelloOrders_voidManuallyConfirm",
          "Does your payment provider show that nothing was captured and that the money is released? Then you can mark the authorisation as voided here.",
        )}`,
        confirmLabel: localizeTerm(this, "merchelloOrders_voidManuallyConfirmButton", "Mark as Voided"),
        color: "danger",
      },
    });
    if (!modalContext) return false;

    try {
      await modalContext.onSubmit();
    } catch {
      return false;
    }

    return this.#isConnected && (await this._sendVoid(payment, true)) === "";
  }

  private _renderPayment(payment: PaymentDto): unknown {
    const isRefund = payment.paymentType === PaymentType.Refund ||
                     payment.paymentType === PaymentType.PartialRefund;
    const isChargeback = payment.paymentType === PaymentType.Chargeback;
    const isDebit = isRefund || isChargeback;
    const isAuthorized = !isDebit && payment.isPaymentSuccessful && payment.captureStatus === PaymentCaptureStatus.Authorized;
    const isVoided = !isDebit && payment.captureStatus === PaymentCaptureStatus.Voided;
    const isFailed = !payment.isPaymentSuccessful && !isVoided;
    const isProcessing = this._processingPaymentId === payment.id;
    const isBusy = isProcessing || this.dialogs.isOpen;
    const isCapturingInline = this._capturingPaymentId === payment.id;
    const storeCurrencyCode = this._status?.storeCurrencyCode;
    const storeCurrencySymbol = this._status?.storeCurrencySymbol;
    const isMultiCurrency = Boolean(
      storeCurrencyCode &&
      payment.currencyCode &&
      payment.currencyCode.toUpperCase() !== storeCurrencyCode.toUpperCase()
    );
    const refundTypeLabel =
      payment.paymentType === PaymentType.PartialRefund
        ? localizeTerm(this, "merchelloOrders_partialRefund", "Partial Refund")
        : localizeTerm(this, "merchelloOrders_fullRefund", "Full Refund");
    const chargebackLabel = localizeTerm(this, "merchelloOrders_chargeback", "Chargeback");
    const titleText = isChargeback
      ? `${chargebackLabel}${payment.paymentMethod ? ` (${payment.paymentMethod})` : ""}`
      : isRefund
        ? `${refundTypeLabel}${payment.paymentMethod ? ` (${payment.paymentMethod})` : ""}`
        : (payment.paymentMethod ?? localizeTerm(this, "merchelloOrders_payment", "Payment"));
    const refundLabel = localizeTerm(this, "merchelloOrders_refund", "Refund");

    return html`
      <div class="payment-item ${isDebit ? 'refund' : ''} ${isFailed || isVoided ? 'failed' : ''} ${isAuthorized ? 'authorized-item' : ''} ${payment.isDisputed || isChargeback ? 'disputed-item' : ''}">
        <div class="payment-main">
          <div class="payment-info">
            <div class="payment-method">
              ${isChargeback
                ? html`<uui-icon name="icon-alert"></uui-icon>`
                : isRefund
                  ? html`<uui-icon name="icon-undo"></uui-icon>`
                  : html`<uui-icon name="icon-credit-card"></uui-icon>`}
              <span>${titleText}</span>
              ${payment.paymentProviderAlias
                ? html`<span class="provider-badge">${payment.paymentProviderAlias}</span>`
                : nothing}
              ${isAuthorized
                ? html`<span class="authorized-badge">
                    ${payment.captureStatusLabel
                      ? localizeStatusLabel(this, payment.captureStatusLabel)
                      : localizeTerm(this, "merchelloStatus_authorised", "Authorised")}
                  </span>`
                : nothing}
              ${isVoided
                ? html`<span class="voided-badge">
                    ${payment.captureStatusLabel
                      ? localizeStatusLabel(this, payment.captureStatusLabel)
                      : localizeTerm(this, "merchelloStatus_voided", "Voided")}
                  </span>`
                : nothing}
              ${isFailed
                ? html`<span class="failed-badge">${localizeTerm(this, "merchelloStatus_failed", "Failed")}</span>`
                : nothing}
              ${payment.isDisputed
                ? html`<span class="failed-badge">${localizeTerm(this, "merchelloOrders_disputed", "Disputed")}</span>`
                : payment.disputeStatus
                  ? html`<span class="provider-badge">
                      ${localizeTerm(
                        this,
                        "merchelloOrders_disputeLabel",
                        "Dispute: %0%",
                        formatDisputeStatus(this, payment.disputeStatus),
                      )}
                    </span>`
                  : nothing}
            </div>
            <div class="payment-date">${formatDateTime(payment.dateCreated)}</div>
            ${payment.dateCapturedUtc && !isDebit && payment.authorizedAmount != null
              ? html`<div class="payment-date">
                  ${localizeTerm(
                    this,
                    "merchelloOrders_capturedMeta",
                    "Captured %0% (authorised %1%)",
                    formatDateTime(payment.dateCapturedUtc),
                    formatCurrency(payment.authorizedAmount, payment.currencyCode, payment.currencySymbol),
                  )}
                </div>`
              : nothing}
            ${payment.isDisputed || payment.disputeReason
              ? html`<div class="dispute-detail">
                  ${payment.disputeReason
                    ? localizeTerm(
                        this,
                        "merchelloOrders_disputeDetailWithReason",
                        "Dispute (%0%): %1%",
                        formatDisputeStatus(this, payment.disputeStatus),
                        formatDisputeReason(this, payment.disputeReason),
                      )
                    : localizeTerm(
                        this,
                        "merchelloOrders_disputeDetail",
                        "Dispute (%0%)",
                        formatDisputeStatus(this, payment.disputeStatus),
                      )}
                </div>`
              : nothing}
            ${payment.transactionId
              ? html`<div class="transaction-id-row">
                  <span class="transaction-id">
                    ${localizeTerm(this, "merchelloOrders_idPrefix", "ID:")} <code>${payment.transactionId}</code>
                  </span>
                  <uui-button
                    look="secondary"
                    compact
                    label=${this._copiedTransactionId === payment.transactionId
                      ? localizeTerm(this, "merchelloOrders_copiedTransactionIdLabel", "Copied transaction ID")
                      : localizeTerm(this, "merchelloOrders_copyTransactionIdLabel", "Copy transaction ID")}
                    @click=${() => this._copyTransactionId(payment.transactionId!)}
                  >
                    <uui-icon name=${this._copiedTransactionId === payment.transactionId ? "icon-check" : "icon-documents"}></uui-icon>
                  </uui-button>
                </div>`
              : nothing}
            ${payment.settlementAmount != null && payment.settlementCurrencyCode
              ? html`<div class="settlement-info">
                  ${localizeTerm(this, "merchelloOrders_settledPrefix", "Settled:")}
                  ${formatCurrency(Math.abs(payment.settlementAmount), payment.settlementCurrencyCode)}
                  ${payment.settlementExchangeRate != null
                    ? html` <span>
                        ${payment.settlementExchangeRateSource
                          ? localizeTerm(
                              this,
                              "merchelloOrders_rateMetaWithSource",
                              "(rate: %0%, %1%)",
                              payment.settlementExchangeRate,
                              payment.settlementExchangeRateSource,
                            )
                          : localizeTerm(
                              this,
                              "merchelloOrders_rateMeta",
                              "(rate: %0%)",
                              payment.settlementExchangeRate,
                            )}
                      </span>`
                    : nothing}
                </div>`
              : nothing}
            ${payment.riskScore != null
              ? html`<div class="risk-score ${payment.riskLevel ? `${payment.riskLevel}-risk` : 'minimal-risk'}">
                  ${localizeTerm(this, "merchelloOrders_riskScore", "Risk: %0%%", payment.riskScore)}
                  ${payment.riskScoreSource ? html`<span class="risk-source">(${payment.riskScoreSource})</span>` : nothing}
                </div>`
              : nothing}
            ${payment.description
              ? html`<div class="payment-description">${payment.description}</div>`
              : nothing}
            ${payment.refundReason
              ? html`<div class="refund-reason">
                  ${localizeTerm(this, "merchelloOrders_reasonPrefix", "Reason: %0%", payment.refundReason)}
                </div>`
              : nothing}
          </div>
          <div class="payment-amount-col">
            <div class="payment-amount ${isDebit ? 'negative' : ''} ${isFailed || isVoided ? 'failed-amount' : ''}">
              ${isDebit ? '-' : ''}${formatCurrency(Math.abs(payment.amount), payment.currencyCode, payment.currencySymbol)}
            </div>
            ${isMultiCurrency && payment.amountInStoreCurrency != null && storeCurrencyCode
              ? html`<div class="payment-store-equivalent">
                  ≈ ${isDebit ? '-' : ''}${formatCurrency(Math.abs(payment.amountInStoreCurrency), storeCurrencyCode, storeCurrencySymbol)}
                </div>`
              : nothing}
          </div>
          <div class="payment-actions">
            ${this._canWriteOrders && isAuthorized && !isCapturingInline
              ? html`
                  <uui-button
                    look="primary"
                    color="positive"
                    label=${localizeTerm(this, "merchelloOrders_capturePaymentLabel", "Capture payment")}
                    ?disabled=${isBusy}
                    @click=${() => this._startCapture(payment)}
                  >
                    ${localizeTerm(this, "merchelloOrders_capture", "Capture")}
                  </uui-button>
                  <uui-button
                    look="secondary"
                    color="danger"
                    label=${localizeTerm(this, "merchelloOrders_voidAuthorisationLabel", "Void authorisation")}
                    ?disabled=${isBusy}
                    @click=${() => this._voidAuthorization(payment)}
                  >
                    ${localizeTerm(this, "merchelloOrders_void", "Void")}
                  </uui-button>
                `
              : nothing}
            ${this._canWriteOrders &&
            !isDebit &&
            (payment.isDisputed || payment.disputeStatus?.toLowerCase() === "resolved_unknown")
              ? html`
                  <uui-button
                    look="secondary"
                    color="warning"
                    label=${localizeTerm(this, "merchelloOrders_resolveDispute", "Resolve Dispute")}
                    ?disabled=${isBusy}
                    @click=${() => this._openResolveDisputeModal(payment, false)}
                  >
                    ${localizeTerm(this, "merchelloOrders_resolveDispute", "Resolve Dispute")}
                  </uui-button>
                `
              : nothing}
            ${this._canWriteOrders &&
            !isDebit &&
            !payment.isDisputed &&
            payment.disputeStatus?.toLowerCase() !== "resolved_unknown" &&
            (payment.chargedBackAmount ?? 0) > 0
              ? html`
                  <uui-button
                    look="secondary"
                    color="positive"
                    label=${localizeTerm(this, "merchelloOrders_markDisputeWonAction", "Mark Dispute Won")}
                    ?disabled=${isBusy}
                    @click=${() => this._openResolveDisputeModal(payment, true)}
                  >
                    ${localizeTerm(this, "merchelloOrders_markDisputeWonAction", "Mark Dispute Won")}
                  </uui-button>
                `
              : nothing}
            ${this._canRefund && !isDebit && payment.isPaymentSuccessful && (payment.refundableAmount > 0 || payment.hasUnconfirmedRefund)
              ? html`
                  <uui-button
                    look="secondary"
                    label=${refundLabel}
                    ?disabled=${this.dialogs.isOpen}
                    @click=${() => this._openRefundModal(payment)}
                  >
                    ${refundLabel}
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
                    label=${localizeTerm(this, "merchelloOrders_captureAmountLabel", "Capture amount")}
                  ></uui-input>
                  <uui-button
                    look="secondary"
                    label=${localizeTerm(this, "merchelloOrders_cancelCaptureLabel", "Cancel capture")}
                    ?disabled=${isBusy}
                    @click=${this._cancelCapture}
                  >
                    ${localizeTerm(this, "merchelloCommon_cancel", "Cancel")}
                  </uui-button>
                  ${payment.canCaptureViaProvider
                    ? html`
                        <uui-button
                          look="primary"
                          color="positive"
                          label=${localizeTerm(this, "merchelloOrders_confirmProviderCaptureLabel", "Confirm provider capture")}
                          ?disabled=${isBusy}
                          @click=${() => this._confirmCapture(payment, false)}
                        >
                          ${isProcessing
                            ? localizeTerm(this, "merchelloOrders_capturing", "Capturing...")
                            : localizeTerm(this, "merchelloOrders_captureViaProvider", "Capture via Provider")}
                        </uui-button>
                        ${this._failedCapturePaymentId === payment.id
                          ? html`
                              <uui-button
                                look="secondary"
                                label=${localizeTerm(this, "merchelloOrders_recordManualCaptureLabel", "Record manual capture")}
                                ?disabled=${isBusy}
                                @click=${() => this._confirmCapture(payment, true)}
                              >
                                ${localizeTerm(this, "merchelloOrders_markCaptured", "Mark Captured")}
                              </uui-button>
                            `
                          : nothing}
                      `
                    : html`
                        <uui-button
                          look="primary"
                          color="positive"
                          label=${localizeTerm(this, "merchelloOrders_recordManualCaptureLabel", "Record manual capture")}
                          ?disabled=${isBusy}
                          @click=${() => this._confirmCapture(payment, true)}
                        >
                          ${isProcessing
                            ? localizeTerm(this, "merchelloOrders_capturing", "Capturing...")
                            : localizeTerm(this, "merchelloOrders_markCaptured", "Mark Captured")}
                        </uui-button>
                      `}
                </div>
                <div class="payment-description">
                  ${this._failedCapturePaymentId === payment.id
                    ? localizeTerm(
                        this,
                        "merchelloOrders_captureFailedHint",
                        "If your payment provider shows that the money was captured, enter that amount and choose Mark Captured.",
                      )
                    : localizeTerm(
                        this,
                        "merchelloOrders_captureAmountHint",
                        "This order owes %0%. What you do not capture is released to the customer, now or when the authorisation expires.",
                        formatCurrency(this._status?.balanceDue ?? 0, this._status?.currencyCode, this._status?.currencySymbol),
                      )}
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
        <div
          class="loading"
          role="status"
          aria-label=${localizeTerm(this, "merchelloOrders_loadingPayments", "Loading payments")}
        >
          <uui-loader></uui-loader>
        </div>
      `;
    }

    if (this._errorMessage) {
      return html`
        <div class="error" role="alert">
          <uui-icon name="icon-alert"></uui-icon>
          <span>${this._errorMessage}</span>
          <uui-button
            look="secondary"
            compact
            label=${localizeTerm(this, "merchelloOrders_retryLoadingPayments", "Retry loading payments")}
            @click=${this._loadPayments}
          >
            ${localizeTerm(this, "merchelloCommon_retry", "Retry")}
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
    const recordPaymentLabel = localizeTerm(this, "merchelloOrders_recordPayment", "Record Payment");
    const issueRefundLabel = localizeTerm(this, "merchelloOrders_issueRefund", "Issue Refund");

    return html`
      <div class="payment-panel">
        <!-- Payment Status Summary -->
        <div class="status-summary">
          <div class="status-header">
            <div class="status-badges">
              <span class="status-badge ${status?.statusCssClass ?? 'unpaid'}">
                ${status?.statusDisplay
                  ? localizeStatusLabel(this, status.statusDisplay, status.statusCssClass)
                  : localizeTerm(this, "merchelloCommon_unknown", "Unknown")}
              </span>
              ${status?.isCancelled
                ? html`<span class="status-badge refunded">${localizeTerm(this, "merchelloStatus_cancelled", "Cancelled")}</span>`
                : nothing}
              ${status?.maxRiskScore != null
                ? html`<span class="risk-badge ${status.riskLevel ? `${status.riskLevel}-risk` : 'minimal-risk'}">
                    <uui-icon name="icon-alert"></uui-icon>
                    ${status.maxRiskScoreSource
                      ? localizeTerm(
                          this,
                          "merchelloOrders_riskScoreWithSource",
                          "Risk: %0%% (%1%)",
                          status.maxRiskScore,
                          status.maxRiskScoreSource,
                        )
                      : localizeTerm(this, "merchelloOrders_riskScore", "Risk: %0%%", status.maxRiskScore)}
                  </span>`
                : nothing}
            </div>
            ${this._canWriteOrders && status?.canRecordPayment
              ? html`
                <uui-button
                  look="primary"
                  color="positive"
                  label=${recordPaymentLabel}
                  ?disabled=${this.dialogs.isOpen}
                  @click=${this._openManualPaymentModal}
                >
                    <uui-icon name="icon-add"></uui-icon>
                    ${recordPaymentLabel}
                  </uui-button>
                `
              : nothing}
          </div>

          ${status != null && status.hasActiveDispute
            ? html`
                <div class="dispute-alert" role="alert">
                  <uui-icon name="icon-alert"></uui-icon>
                  <span>
                    ${localizeTerm(
                      this,
                      "merchelloOrders_activeDisputeAlert",
                      "An active payment dispute / chargeback is open on this invoice. Unshipped orders have been placed on hold pending review.",
                    )}
                  </span>
                </div>
              `
            : status != null && (status.totalChargedBack ?? 0) > 0
              ? html`
                  <div class="dispute-alert" role="alert">
                    <uui-icon name="icon-alert"></uui-icon>
                    <span>
                      ${localizeTerm(
                        this,
                        "merchelloOrders_lostChargebackAlert",
                        "%0% was clawed back following a lost dispute. Further payment collection, payment links, and returns are restricted on this invoice.",
                        formatCurrency(status.totalChargedBack!, status.currencyCode, status.currencySymbol),
                      )}
                    </span>
                  </div>
                `
              : nothing}

          ${status != null && status.creditDue > 0
            ? (() => {
                const refundablePayment = this._payments.find(
                  (p) => p.paymentType === PaymentType.Payment && p.isPaymentSuccessful && p.refundableAmount > 0,
                );
                const creditDueFormatted = formatCurrency(status.creditDue, status.currencyCode, status.currencySymbol);
                return html`
                  <div class="overpaid-alert" role="status">
                    <uui-icon name="icon-alert"></uui-icon>
                    <span class="overpaid-alert-text">
                      ${isMultiCurrencyStatus && status.creditDueInStoreCurrency != null
                        ? localizeTerm(
                            this,
                            "merchelloOrders_overpaidAlertWithStore",
                            "This invoice has been overpaid by %0% (≈ %1%). A refund is recommended.",
                            creditDueFormatted,
                            formatCurrency(status.creditDueInStoreCurrency, status.storeCurrencyCode, status.storeCurrencySymbol),
                          )
                        : localizeTerm(
                            this,
                            "merchelloOrders_overpaidAlert",
                            "This invoice has been overpaid by %0%. A refund is recommended.",
                            creditDueFormatted,
                          )}
                    </span>
                    ${this._canRefund && refundablePayment
                      ? html`
                          <uui-button
                            look="primary"
                            color="warning"
                            compact
                            label=${issueRefundLabel}
                            ?disabled=${this.dialogs.isOpen}
                            @click=${() => this._openRefundModal(refundablePayment)}
                          >
                            ${issueRefundLabel}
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
                const isBalanceDue = status.balanceStatusCssClass === 'underpaid';
                return html`
                <div class="status-details">
                  <div class="status-row">
                    <span>${localizeTerm(this, "merchelloOrders_invoiceTotal", "Invoice Total")}</span>
                    <span class="status-amount-stack">
                      <span>${formatCurrency(status.invoiceTotal, status.currencyCode, status.currencySymbol)}</span>
                      ${isMultiCurrency && status.invoiceTotalInStoreCurrency != null
                        ? html`<small class="status-store-equivalent">≈ ${formatCurrency(status.invoiceTotalInStoreCurrency, status.storeCurrencyCode, status.storeCurrencySymbol)}</small>`
                        : nothing}
                    </span>
                  </div>
                  <div class="status-row">
                    <span>${localizeTerm(this, "merchelloOrders_totalPaid", "Total Paid")}</span>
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
                          <span>
                            ${localizeTerm(
                              this,
                              "merchelloOrders_totalAuthorisedAwaitingCapture",
                              "Total Authorised (Awaiting Capture)",
                            )}
                          </span>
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
                          <span>${localizeTerm(this, "merchelloOrders_totalRefunded", "Total Refunded")}</span>
                          <span class="status-amount-stack">
                            <span class="negative">-${formatCurrency(status.totalRefunded, status.currencyCode, status.currencySymbol)}</span>
                            ${isMultiCurrency && status.totalRefundedInStoreCurrency != null
                              ? html`<small class="status-store-equivalent">≈ -${formatCurrency(status.totalRefundedInStoreCurrency, status.storeCurrencyCode, status.storeCurrencySymbol)}</small>`
                              : nothing}
                          </span>
                        </div>
                      `
                    : nothing}
                  ${(status.totalChargedBack ?? 0) > 0
                    ? html`
                        <div class="status-row">
                          <span>${localizeTerm(this, "merchelloOrders_totalChargedBack", "Total Charged Back")}</span>
                          <span class="status-amount-stack">
                            <span class="negative">-${formatCurrency(status.totalChargedBack!, status.currencyCode, status.currencySymbol)}</span>
                            ${isMultiCurrency && status.totalChargedBackInStoreCurrency != null
                              ? html`<small class="status-store-equivalent">≈ -${formatCurrency(status.totalChargedBackInStoreCurrency, status.storeCurrencyCode, status.storeCurrencySymbol)}</small>`
                              : nothing}
                          </span>
                        </div>
                      `
                    : nothing}
                  ${status.creditDue > 0
                    ? html`
                        <div class="status-row total overpaid">
                          <span>${localizeBalanceStatusLabel(this, status.balanceStatusLabel)}</span>
                          <span class="status-amount-stack">
                            <span class="warning">${formatCurrency(status.creditDue, status.currencyCode, status.currencySymbol)}</span>
                            ${isMultiCurrency && status.creditDueInStoreCurrency != null
                              ? html`<small class="status-store-equivalent">≈ ${formatCurrency(status.creditDueInStoreCurrency, status.storeCurrencyCode, status.storeCurrencySymbol)}</small>`
                              : nothing}
                          </span>
                        </div>
                      `
                    : status.balanceStatusLabel ||
                        (status.status !== InvoicePaymentStatus.ChargedBack &&
                          status.status !== InvoicePaymentStatus.Refunded &&
                          !status.isCancelled)
                      ? html`
                          <div class="status-row total">
                            <span>
                              ${status.balanceStatusLabel
                                ? localizeBalanceStatusLabel(this, status.balanceStatusLabel)
                                : localizeTerm(this, "merchelloOrders_statusBalanceDue", "Balance Due")}
                            </span>
                            <span class="status-amount-stack">
                              <span class="${isBalanceDue ? 'negative' : ''}">
                                ${formatCurrency(isBalanceDue ? status.balanceDue : 0, status.currencyCode, status.currencySymbol)}
                              </span>
                              ${isMultiCurrency && status.balanceDueInStoreCurrency != null
                                ? html`<small class="status-store-equivalent">≈ ${formatCurrency(isBalanceDue ? status.balanceDueInStoreCurrency : 0, status.storeCurrencyCode, status.storeCurrencySymbol)}</small>`
                                : nothing}
                            </span>
                          </div>
                        `
                      : nothing}
                </div>
              `;
              })()
            : nothing}
        </div>

        <!-- Payments List -->
        <div class="payments-section">
          <h3>${localizeTerm(this, "merchelloOrders_paymentHistory", "Payment History")}</h3>
          ${this._payments.length === 0
            ? html`<p class="no-payments">${localizeTerm(this, "merchelloOrders_noPaymentsRecorded", "No payments recorded yet.")}</p>`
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

    .status-badge.unpaid,
    .status-badge.charged-back {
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
      border-inline-start: 4px solid var(--merchello-color-warning-status-background, #8a6500);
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
      border-inline-start: 3px solid var(--merchello-color-warning-status-background, #8a6500);
    }

    .payment-item.failed {
      background: var(--uui-color-surface-alt);
      border-inline-start: 3px solid var(--uui-color-danger);
      opacity: 0.85;
    }

    .payment-item.authorized-item {
      border-inline-start: 3px solid var(--merchello-color-warning-status-background, #8a6500);
    }

    .payment-item.disputed-item {
      border-inline-start: 3px solid var(--uui-color-danger);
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
      border-inline-start: 4px solid var(--uui-color-danger);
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
      padding-inline-start: var(--uui-size-space-4);
      border-inline-start: 2px solid var(--uui-color-border);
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
