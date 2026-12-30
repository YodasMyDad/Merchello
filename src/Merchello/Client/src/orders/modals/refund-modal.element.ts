import { html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbModalBaseElement } from "@umbraco-cms/backoffice/modal";
import { umbFocus } from "@umbraco-cms/backoffice/lit-element";
import { MerchelloApi } from "@api/merchello-api.js";
import { getStoreSettings } from "@api/store-settings.js";
import { formatCurrency, formatShortDate, getCurrencyStep } from "@shared/utils/formatting.js";
import { PaymentType, type RefundPreviewDto, type UnconfirmedRefundDto } from "@orders/types/order.types.js";
import { UnconfirmedRefundAction } from "@returns/types/return.types.js";
import type { RefundModalData, RefundModalValue, RefundResponse } from "@orders/modals/refund-modal.token.js";
import { modalLayoutStyles } from "@shared/styles/modal-layout.styles.js";
import { localizeTerm } from "@localization/utils/localize.js";

const REFUND_FORM_ID = "MerchelloRefundForm";

@customElement("merchello-refund-modal")
export class MerchelloRefundModalElement extends UmbModalBaseElement<
  RefundModalData,
  RefundModalValue
> {
  @state() private _amount: number = 0;
  @state() private _amountInput: string = "";
  @state() private _effectiveRefundableAmount: number = 0;
  @state() private _reason: string = "";
  @state() private _isManualRefund: boolean = false;
  @state() private _isPreviewing: boolean = false;
  @state() private _isPreviewPending: boolean = false;
  @state() private _isSaving: boolean = false;
  @state() private _errorMessage: string | null = null;
  @state() private _quickAmountPercentages: number[] = [50];
  @state() private _preview: RefundPreviewDto | null = null;
  @state() private _unconfirmedAnswers: Record<string, UnconfirmedRefundAction> = {};
  @state() private _hasAnswered = false;

  #previewRequestId = 0;
  #amountPreviewTimer?: ReturnType<typeof setTimeout>;
  #idempotencyKey = this.#generateIdempotencyKey();
  #lastAttemptFingerprint: string | null = null;

  #generateIdempotencyKey(): string {
    return typeof crypto !== "undefined" && typeof crypto.randomUUID === "function"
      ? `refund-${crypto.randomUUID()}`
      : `refund-${Date.now()}-${Math.random().toString(36).slice(2)}`;
  }

  #buildPayloadFingerprint(): string {
    return JSON.stringify({
      amount: this._amount,
      reason: this._reason.trim(),
      isManualRefund: this._isManualRefund,
    });
  }

  override connectedCallback(): void {
    super.connectedCallback();
    const payment = this.data?.payment;
    this._effectiveRefundableAmount = payment?.refundableAmount ?? 0;

    // Force manual refund if no provider alias, provider is "manual" (case-insensitive), or provider cannot refund
    const isManualAlias = !payment?.paymentProviderAlias ||
      payment.paymentProviderAlias.toLowerCase() === "manual";
    this._isManualRefund = isManualAlias || !payment?.canRefundViaProvider;

    // Default to suggested amount (overpayment) if provided & allowed, otherwise full refundable amount
    const defaultAmount = this._isFullRefundLocked
      ? this._effectiveRefundableAmount
      : (this.data?.suggestedRefundAmount ?? this._effectiveRefundableAmount);
    this._amount = defaultAmount;
    this._amountInput = defaultAmount > 0 ? String(defaultAmount) : "";

    // Load quick amount percentages from settings
    this._loadSettings();

    // Fetch initial refund preview to surface server-evaluated cap and store-currency conversion
    if (payment?.id && (defaultAmount > 0 || payment.hasUnconfirmedRefund)) {
      void this._previewRefundAmount(payment.id, defaultAmount, false);
    }
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    if (this.#amountPreviewTimer) {
      clearTimeout(this.#amountPreviewTimer);
      this.#amountPreviewTimer = undefined;
    }
  }

  /** Whether the payment has a non-manual provider alias */
  private get _hasProviderAlias(): boolean {
    const alias = this.data?.payment?.paymentProviderAlias;
    return !!alias && alias.toLowerCase() !== "manual";
  }

  /** Whether provider-based refund is available */
  private get _canRefundViaProvider(): boolean {
    return this.data?.payment?.canRefundViaProvider ?? false;
  }

  /** Whether provider requires full refunds only (locks partial editing unless recording manual refund) */
  private get _isFullRefundLocked(): boolean {
    const payment = this.data?.payment;
    return Boolean(
      payment?.canRefundViaProvider &&
      !payment.supportsPartialRefunds &&
      !this._isManualRefund
    );
  }

  private async _loadSettings(): Promise<void> {
    const settings = await getStoreSettings();
    if (!this.isConnected) return;
    this._quickAmountPercentages = settings.refundQuickAmountPercentages;
  }

  /**
   * Preview refund calculation using backend API for proper currency rounding and cap evaluation.
   */
  private async _previewRefund(paymentId: string, percentage?: number): Promise<void> {
    if (this.#amountPreviewTimer) {
      clearTimeout(this.#amountPreviewTimer);
      this.#amountPreviewTimer = undefined;
    }
    const requestId = ++this.#previewRequestId;
    this._isPreviewing = true;
    this._isPreviewPending = true;
    const { data, error } = await MerchelloApi.previewRefund(paymentId, { percentage });

    if (!this.isConnected || requestId !== this.#previewRequestId) return;
    this._isPreviewing = false;
    this._isPreviewPending = false;

    if (error || !data) {
      this._errorMessage =
        error?.message ||
        localizeTerm(
          this,
          "merchelloOrders_unableToPreviewRefund",
          "Unable to preview refund amount. Please enter an amount manually.",
        );
      return;
    }

    this._errorMessage = null;
    this._preview = data;
    this._effectiveRefundableAmount = data.refundableAmount;
    this._amount = data.requestedAmount;
    this._amountInput = String(data.requestedAmount);
  }

  /** Returns whether the server answered */
  private async _previewRefundAmount(paymentId: string, amount: number, showBusy: boolean): Promise<boolean> {
    const requestId = ++this.#previewRequestId;
    this._isPreviewPending = true;
    if (showBusy) {
      this._isPreviewing = true;
    }

    const { data } = await MerchelloApi.previewRefund(paymentId, { amount });
    if (!this.isConnected || requestId !== this.#previewRequestId) return false;
    this._isPreviewPending = false;
    if (showBusy) {
      this._isPreviewing = false;
    }

    if (data) {
      this._preview = data;
      this._effectiveRefundableAmount = data.refundableAmount;
    }
    return Boolean(data);
  }

  private _handleAmountInput(e: Event): void {
    // Cancel any in-flight preview so slow responses never overwrite manual input
    this.#previewRequestId++;
    this._isPreviewing = false;
    this._preview = null;
    if (this.#amountPreviewTimer) {
      clearTimeout(this.#amountPreviewTimer);
      this.#amountPreviewTimer = undefined;
    }

    const raw = (e.target as HTMLInputElement).value;
    this._amountInput = raw;
    const parsed = raw.trim() === "" ? 0 : Number(raw);
    this._amount = Number.isFinite(parsed) ? parsed : 0;
    this._errorMessage = null;

    const paymentId = this.data?.payment?.id;
    if (paymentId && Number.isFinite(this._amount) && this._amount > 0) {
      const targetAmount = this._amount;
      this._isPreviewPending = true;
      this.#amountPreviewTimer = setTimeout(() => {
        this.#amountPreviewTimer = undefined;
        void this._previewRefundAmount(paymentId, targetAmount, false);
      }, 250);
    } else {
      this._isPreviewPending = false;
    }
  }

  private _handleManualRefundToggle(checked: boolean): void {
    if (!this._canRefundViaProvider) return;
    this._isManualRefund = checked;
    // Switching back to a full-refund-only provider resets the amount to the full refundable amount
    if (this._isFullRefundLocked) {
      this.#previewRequestId++;
      if (this.#amountPreviewTimer) {
        clearTimeout(this.#amountPreviewTimer);
        this.#amountPreviewTimer = undefined;
      }
      this._isPreviewing = false;
      this._preview = null;
      this._amount = this._effectiveRefundableAmount;
      this._amountInput = String(this._effectiveRefundableAmount);
      const paymentId = this.data?.payment?.id;
      if (paymentId && this._amount > 0) {
        void this._previewRefundAmount(paymentId, this._amount, false);
      } else {
        this._isPreviewPending = false;
      }
    }
    this._errorMessage = null;
  }

  private async _handleSubmit(e: SubmitEvent): Promise<void> {
    e.preventDefault();
    await this._handleSave();
  }

  private async _handleSave(): Promise<void> {
    if (this._isSaving || this._isPreviewing || this._isPreviewPending || this._hasUnconfirmedRefund) return;
    const payment = this.data?.payment;
    if (!payment) return;

    if (!this._reason.trim()) {
      this._errorMessage = localizeTerm(
        this,
        "merchelloOrders_refundReasonRequiredError",
        "Refund reason is required.",
      );
      return;
    }

    if (!Number.isFinite(this._amount) || this._amount <= 0) {
      this._errorMessage = localizeTerm(
        this,
        "merchelloOrders_refundAmountGreaterThanZeroError",
        "Please enter a refund amount greater than zero.",
      );
      return;
    }

    if (this._amount > this._effectiveRefundableAmount) {
      this._errorMessage = localizeTerm(
        this,
        "merchelloOrders_refundAmountExceedsRefundableError",
        "Refund amount cannot exceed refundable amount (%0%).",
        formatCurrency(this._effectiveRefundableAmount, payment.currencyCode, payment.currencySymbol),
      );
      return;
    }

    if (this._preview?.isRefundLimitExceeded) {
      this._errorMessage =
        this._preview.refundLimitExceededReason ||
        localizeTerm(
          this,
          "merchelloOrders_refundLimitExceededDefault",
          "This refund exceeds your configured refund limit.",
        );
      return;
    }

    this._isSaving = true;
    this._errorMessage = null;

    const payloadFingerprint = this.#buildPayloadFingerprint();
    if (this.#lastAttemptFingerprint !== null && this.#lastAttemptFingerprint !== payloadFingerprint) {
      this.#idempotencyKey = this.#generateIdempotencyKey();
    }
    this.#lastAttemptFingerprint = payloadFingerprint;

    const request = MerchelloApi.processRefund(payment.id, {
      amount: this._amount,
      reason: this._reason.trim(),
      isManualRefund: this._isManualRefund,
      idempotencyKey: this.#idempotencyKey,
    }).then(({ error, statusCode }): RefundResponse => ({ error, statusCode, isRefunded: !error }));
    this.data?.onRequest?.(request);
    const { error, statusCode } = await request;

    if (!this.isConnected) return;

    if (error) {
      this._errorMessage = error.message;
      // Shows the question for staff when the gateway gave no clear answer
      const isAnswered = await this._previewRefundAmount(payment.id, this._amount, false);
      const isRefused = statusCode !== undefined && statusCode >= 400 && statusCode < 500;
      if (isRefused && isAnswered && !this._hasUnconfirmedRefund) {
        // That refund is over. The next try is a new one, and the server does not accept the old key for it.
        this.#idempotencyKey = this.#generateIdempotencyKey();
      }
      this._isSaving = false;
      return;
    }

    this._isSaving = false;
    this.value = { refunded: true };
    this.modalContext?.submit();
  }

  /** Whether earlier refunds have to be answered before anything else can be refunded */
  private get _hasUnconfirmedRefund(): boolean {
    return Boolean(this._preview?.unconfirmedRefunds?.length || this._preview?.unconfirmedReturn);
  }

  private async _handleResolve(refund: UnconfirmedRefundDto): Promise<void> {
    const action = this._unconfirmedAnswers[refund.id];
    const payment = this.data?.payment;
    if (this._isSaving || !payment) return;
    if (action === undefined) {
      this._errorMessage = this._getChooseLabel();
      return;
    }

    this._isSaving = true;
    this._errorMessage = null;
    const request = MerchelloApi.resolveUnconfirmedRefund(refund.paymentId, refund.id, action).then(
      ({ error }): RefundResponse => ({
        error,
        isRefunded: !error && action !== UnconfirmedRefundAction.TreatAsNotRefunded,
      }),
    );
    this.data?.onRequest?.(request);
    const { error, isRefunded } = await request;
    if (!this.isConnected) return;

    if (isRefunded) {
      this._isSaving = false;
      this.value = { refunded: true };
      this.modalContext?.submit();
      return;
    }

    // A refund that was not made can be refunded now, and the totals that the window was opened with are old
    if (!error) {
      this._hasAnswered = true;
      this.#idempotencyKey = this.#generateIdempotencyKey();
    }
    await this._previewRefund(payment.id);
    if (!this.isConnected) return;
    if (error) this._errorMessage = error.message;
    this._isSaving = false;
  }

  private _getChooseLabel(): string {
    return localizeTerm(this, "merchelloReturns_unconfirmedChoose", "Choose what the payment gateway shows");
  }

  private _renderUnconfirmedRefunds() {
    return html`
      <uui-box
        headline=${localizeTerm(this, "merchelloOrders_unconfirmedRefundsHeading", "Refunds without a clear answer")}
      >
        ${this._preview?.unconfirmedRefunds?.length
          ? html`<p class="unconfirmed-intro">
              ${localizeTerm(
                this,
                "merchelloOrders_unconfirmedRefundsIntro",
                "The payment gateway did not say whether this money went back. Check there, and record the answer here before you refund anything else.",
              )}
            </p>`
          : nothing}
        ${this._preview?.unconfirmedRefunds?.map((refund) => this._renderUnconfirmedRefund(refund))}
        ${this._preview?.unconfirmedReturn ? html`<p role="status">${this._preview.unconfirmedReturn}</p>` : nothing}
      </uui-box>
    `;
  }

  private _renderUnconfirmedRefund(refund: UnconfirmedRefundDto) {
    if (refund.isBeingSent) {
      return html`<p role="status">
        ${localizeTerm(
          this,
          "merchelloOrders_unconfirmedRefundBeingSent",
          "A refund of %0% is being sent now. Wait two minutes, then open this window again.",
          refund.formattedAmount,
        )}
      </p>`;
    }

    if (refund.isReturnRefund) {
      return html`<p role="status">
        ${localizeTerm(
          this,
          "merchelloOrders_unconfirmedRefundOnReturn",
          "A refund of %0% belongs to a return. Record the answer on that return.",
          refund.formattedAmount,
        )}
      </p>`;
    }

    const label = localizeTerm(
      this,
      "merchelloReturns_unconfirmedRefundQuestion",
      "Refund of %0% to %1%: what does the payment gateway show?",
      refund.formattedAmount,
      refund.providerAlias || localizeTerm(this, "merchelloReturns_paymentLabel", "Payment"),
    );
    const answer = this._unconfirmedAnswers[refund.id];
    const options = [
      { name: this._getChooseLabel(), value: "", selected: answer === undefined },
      ...(refund.canSendAgain
        ? [
            {
              name: localizeTerm(this, "merchelloReturns_unconfirmedSendAgain", "Not sure: send the same refund again"),
              value: String(UnconfirmedRefundAction.SendAgain),
              selected: answer === UnconfirmedRefundAction.SendAgain,
            },
          ]
        : []),
      {
        name: localizeTerm(this, "merchelloReturns_unconfirmedRecord", "It was refunded: only record it"),
        value: String(UnconfirmedRefundAction.RecordAsRefunded),
        selected: answer === UnconfirmedRefundAction.RecordAsRefunded,
      },
      ...(refund.notRefundedNeedsColleague
        ? []
        : [
            {
              name: localizeTerm(this, "merchelloReturns_unconfirmedNotMade", "It was not refunded: make a new refund"),
              value: String(UnconfirmedRefundAction.TreatAsNotRefunded),
              selected: answer === UnconfirmedRefundAction.TreatAsNotRefunded,
            },
          ]),
    ];
    const saveLabel = localizeTerm(this, "merchelloCommon_save", "Save");
    return html`
      <div class="unconfirmed-refund">
        <uui-label for="unconfirmed-refund-${refund.id}">${label}</uui-label>
        ${refund.notRefundedNeedsColleague
          ? html`<p class="unconfirmed-intro">
              ${localizeTerm(
                this,
                "merchelloOrders_unconfirmedRefundNeedsColleague",
                "You started this refund, and what you may refund is limited. If it was not refunded, someone else who may refund payments has to record that.",
              )}
            </p>`
          : nothing}
        <uui-select
          id="unconfirmed-refund-${refund.id}"
          label=${label}
          .options=${options}
          ?disabled=${this._isSaving}
          @change=${(e: Event) => {
            const value = (e.target as HTMLSelectElement).value;
            const { [refund.id]: _previous, ...others } = this._unconfirmedAnswers;
            this._unconfirmedAnswers =
              value === "" ? others : { ...others, [refund.id]: Number(value) as UnconfirmedRefundAction };
            this._errorMessage = null;
          }}
        ></uui-select>
        <uui-button
          type="button"
          look="primary"
          color="positive"
          label=${saveLabel}
          .state=${this._isSaving ? "waiting" : undefined}
          ?disabled=${this._isSaving || answer === undefined}
          @click=${() => this._handleResolve(refund)}
        >
          ${saveLabel}
        </uui-button>
      </div>
    `;
  }

  private _handleCancel(): void {
    this.modalContext?.reject();
  }

  private _getRefundReasonPresets(): string[] {
    return [
      localizeTerm(this, "merchelloOrders_refundReasonCustomerRequested", "Customer requested"),
      localizeTerm(this, "merchelloOrders_refundReasonDamaged", "Damaged or defective"),
      localizeTerm(this, "merchelloOrders_refundReasonOutOfStock", "Item out of stock"),
      localizeTerm(this, "merchelloOrders_refundReasonDuplicate", "Duplicate payment"),
      localizeTerm(this, "merchelloOrders_refundReasonAdjustment", "Order adjustment"),
    ];
  }

  override render() {
    const payment = this.data?.payment;
    if (!payment) return nothing;
    const currencyStep = getCurrencyStep(payment.currencyCode);
    const storeCurrencyCode = this.data?.storeCurrencyCode;
    const storeCurrencySymbol = this.data?.storeCurrencySymbol;
    const isMultiCurrency = Boolean(
      storeCurrencyCode &&
      payment.currencyCode &&
      payment.currencyCode.toUpperCase() !== storeCurrencyCode.toUpperCase()
    );
    const refundableAmount = this._effectiveRefundableAmount;
    const hasExplicitReversalBreakdown =
      payment.refundedAmount !== undefined ||
      payment.chargedBackAmount !== undefined ||
      Array.isArray(payment.refunds);
    const derivedRefunded =
      payment.refunds
        ?.filter(
          (r) =>
            r.isPaymentSuccessful &&
            (r.paymentType === PaymentType.Refund || r.paymentType === PaymentType.PartialRefund),
        )
        .reduce((sum, r) => sum + Math.abs(r.amount), 0) ?? 0;
    const derivedChargedBack =
      payment.refunds
        ?.filter((r) => r.isPaymentSuccessful && r.paymentType === PaymentType.Chargeback)
        .reduce((sum, r) => sum + Math.abs(r.amount), 0) ?? 0;
    const chargedBackAmount = payment.chargedBackAmount ?? derivedChargedBack;
    const alreadyRefunded =
      payment.refundedAmount ??
      (hasExplicitReversalBreakdown
        ? derivedRefunded
        : Math.max(0, payment.amount - refundableAmount));
    const exceedsRefundable = Number.isFinite(this._amount) && this._amount > refundableAmount;
    const preview = this._preview;
    const isRefundLimitExceeded = Boolean(preview?.isRefundLimitExceeded);
    const previewStoreCurrencyCode = preview?.storeCurrencyCode ?? storeCurrencyCode ?? payment.currencyCode;
    const previewStoreCurrencySymbol = preview?.storeCurrencySymbol ?? storeCurrencySymbol ?? payment.currencySymbol;
    const providerDisplay = payment.paymentProviderAlias ?? localizeTerm(this, "merchelloOrders_provider", "Provider");
    const submitLabel = this._isManualRefund
      ? localizeTerm(this, "merchelloOrders_recordManualRefund", "Record Manual Refund")
      : localizeTerm(this, "merchelloOrders_refundViaProvider", "Refund via %0%", providerDisplay);
    const fullRefundLabel = localizeTerm(this, "merchelloOrders_fullRefund", "Full Refund");
    const manualRefundCheckboxLabel = localizeTerm(
      this,
      "merchelloOrders_manualRefundCheckboxLabel",
      "Manual refund (already processed externally)",
    );
    const cancelLabel = localizeTerm(this, "merchelloCommon_cancel", "Cancel");

    return html`
      <umb-body-layout headline=${localizeTerm(this, "merchelloOrders_processRefundHeadline", "Process Refund")}>
        <div id="main">
          ${this._errorMessage
            ? html`
                <div class="error-message" role="alert">
                  <uui-icon name="icon-alert"></uui-icon>
                  <span>${this._errorMessage}</span>
                </div>
              `
            : nothing}

          ${this.data?.suggestedRefundAmount != null && this.data.suggestedRefundAmount > 0
            ? html`
                <div class="suggested-amount-info" role="status">
                  <uui-icon name="icon-info"></uui-icon>
                  <span>
                    ${localizeTerm(
                      this,
                      "merchelloOrders_suggestedOverpaymentRefund",
                      "Suggested refund of %0% based on the overpayment amount on this invoice.",
                      formatCurrency(this.data.suggestedRefundAmount, payment.currencyCode, payment.currencySymbol),
                    )}
                  </span>
                </div>
              `
            : nothing}

          <!-- Original Payment Info -->
          <div class="payment-info">
            <h3>${localizeTerm(this, "merchelloOrders_originalPaymentHeading", "Original Payment")}</h3>
            <div class="info-row">
              <span>${localizeTerm(this, "merchelloCommon_amount", "Amount")}:</span>
              <strong>${formatCurrency(payment.amount, payment.currencyCode, payment.currencySymbol)} (${payment.currencyCode})</strong>
            </div>
            ${alreadyRefunded > 0 && !this._hasAnswered
              ? html`
                  <div class="info-row">
                    <span>${localizeTerm(this, "merchelloOrders_alreadyRefundedLabel", "Already Refunded:")}</span>
                    <span>-${formatCurrency(alreadyRefunded, payment.currencyCode, payment.currencySymbol)}</span>
                  </div>
                `
              : nothing}
            ${chargedBackAmount > 0
              ? html`
                  <div class="info-row charged-back-row">
                    <span>${localizeTerm(this, "merchelloOrders_chargedBackLabel", "Charged Back:")}</span>
                    <span>-${formatCurrency(chargedBackAmount, payment.currencyCode, payment.currencySymbol)}</span>
                  </div>
                `
              : nothing}
            ${isMultiCurrency && payment.amountInStoreCurrency != null && storeCurrencyCode
              ? html`
                  <div class="info-row">
                    <span>${localizeTerm(this, "merchelloOrders_storeEquivalentLabel", "Store Equivalent:")}</span>
                    <span>≈ ${formatCurrency(payment.amountInStoreCurrency, storeCurrencyCode, storeCurrencySymbol)}</span>
                  </div>
                `
              : nothing}
            ${payment.settlementAmount != null && payment.settlementCurrencyCode
              ? html`
                  <div class="info-row">
                    <span>${localizeTerm(this, "merchelloOrders_gatewaySettlementLabel", "Gateway Settlement:")}</span>
                    <span>
                      ${formatCurrency(Math.abs(payment.settlementAmount), payment.settlementCurrencyCode)}
                      ${payment.settlementExchangeRate != null
                        ? ` ${payment.settlementExchangeRateSource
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
                              )}`
                        : ""}
                    </span>
                  </div>
                `
              : nothing}
            <div class="info-row">
              <span>${localizeTerm(this, "merchelloCommon_date", "Date")}:</span>
              <span>${formatShortDate(payment.dateCreated)}</span>
            </div>
            <div class="info-row">
              <span>${localizeTerm(this, "merchelloOrders_methodLabel", "Method:")}</span>
              <span>${payment.paymentMethod ?? localizeTerm(this, "merchelloOrders_notAvailable", "N/A")}</span>
            </div>
            ${payment.paymentProviderAlias
              ? html`
                  <div class="info-row">
                    <span>${localizeTerm(this, "merchelloOrders_providerLabel", "Provider:")}</span>
                    <span>${payment.paymentProviderAlias}</span>
                  </div>
                `
              : nothing}
            ${payment.transactionId
              ? html`
                  <div class="info-row">
                    <span>${localizeTerm(this, "merchelloOrders_transactionIdLabel", "Transaction ID:")}</span>
                    <span class="mono">${payment.transactionId}</span>
                  </div>
                `
              : nothing}
            <div class="info-row highlight">
              <span>${localizeTerm(this, "merchelloOrders_refundableAmountLabel", "Refundable Amount:")}</span>
              <strong>${formatCurrency(refundableAmount, payment.currencyCode, payment.currencySymbol)}</strong>
            </div>
            ${payment.canRefundViaProvider && !payment.supportsPartialRefunds
              ? html`
                  <div class="info-row">
                    <span class="full-refund-only">
                      ${localizeTerm(
                        this,
                        "merchelloOrders_providerFullRefundOnly",
                        "This provider only supports full refunds",
                      )}
                    </span>
                  </div>
                `
              : nothing}
            ${preview?.userMaxRefundAmount != null
              ? html`
                  <div class="info-row">
                    <span>${localizeTerm(this, "merchelloOrders_yourRefundLimitLabel", "Your Refund Limit:")}</span>
                    <strong>
                      ${formatCurrency(preview.userMaxRefundAmount, previewStoreCurrencyCode, previewStoreCurrencySymbol)}
                      ${preview.enforceRefundCapPerInvoice
                        ? ` ${localizeTerm(this, "merchelloOrders_capCumulativePerInvoice", "(cumulative per invoice)")}`
                        : ` ${localizeTerm(this, "merchelloOrders_capPerRefund", "(per refund)")}`}
                    </strong>
                  </div>
                `
              : nothing}
            ${isMultiCurrency && preview?.requestedAmountInStoreCurrency != null
              ? html`
                  <div class="info-row">
                    <span>
                      ${localizeTerm(this, "merchelloOrders_requestedStoreEquivalentLabel", "Requested Store Equivalent:")}
                    </span>
                    <span>≈ ${formatCurrency(preview.requestedAmountInStoreCurrency, previewStoreCurrencyCode, previewStoreCurrencySymbol)}</span>
                  </div>
                `
              : nothing}
          </div>

          ${isRefundLimitExceeded
            ? html`
                <div class="provider-warning" role="alert">
                  <uui-icon name="icon-alert"></uui-icon>
                  <div class="warning-content">
                    <strong>${localizeTerm(this, "merchelloOrders_refundLimitExceededHeading", "Refund limit exceeded")}</strong>
                    <p>
                      ${preview?.refundLimitExceededReason ||
                      localizeTerm(
                        this,
                        "merchelloOrders_refundLimitExceededGroupDefault",
                        "This refund exceeds your user group's configured refund limit.",
                      )}
                    </p>
                  </div>
                </div>
              `
            : nothing}

          ${this._hasUnconfirmedRefund ? this._renderUnconfirmedRefunds() : nothing}

          <!-- Refund Form -->
          <uui-box ?hidden=${this._hasUnconfirmedRefund}>
            <uui-form>
              <form id=${REFUND_FORM_ID} @submit=${this._handleSubmit}>
                <uui-form-layout-item>
                  <uui-label slot="label" for="amount" required>
                    ${localizeTerm(this, "merchelloOrders_refundAmountCurrencyLabel", "Refund Amount (%0%)", payment.currencyCode)}
                  </uui-label>
                  <uui-input
                    ${umbFocus()}
                    id="amount"
                    label=${localizeTerm(
                      this,
                      "merchelloOrders_refundAmountCurrencyAriaLabel",
                      "Refund amount (%0%)",
                      payment.currencyCode,
                    )}
                    type="number"
                    min=${currencyStep}
                    max="${refundableAmount}"
                    step=${currencyStep}
                    .value=${this._amountInput}
                    ?readonly=${this._isFullRefundLocked}
                    ?disabled=${this._isSaving || this._isPreviewing}
                    required
                    @input=${this._handleAmountInput}
                  >
                    ${payment.currencySymbol
                      ? html`<span slot="prepend" style="padding: 0 8px; color: var(--uui-color-text-alt);">${payment.currencySymbol}</span>`
                      : nothing}
                  </uui-input>
                  ${exceedsRefundable
                    ? html`
                        <div class="field-error" role="alert">
                          ${localizeTerm(
                            this,
                            "merchelloOrders_amountExceedsRefundableInline",
                            "Amount exceeds the refundable balance of %0%.",
                            formatCurrency(refundableAmount, payment.currencyCode, payment.currencySymbol),
                          )}
                        </div>
                      `
                    : nothing}
                  <div class="amount-buttons">
                    <uui-button
                      look="secondary"
                      label=${fullRefundLabel}
                      compact
                      ?disabled=${this._isSaving || this._isPreviewing}
                      @click=${() => this._previewRefund(payment.id)}
                    >
                      ${this._isPreviewing ? html`<uui-loader-circle></uui-loader-circle>` : fullRefundLabel}
                    </uui-button>
                    ${payment.supportsPartialRefunds || this._isManualRefund
                      ? this._quickAmountPercentages.map(
                          (pct) => html`
                            <uui-button
                              look="secondary"
                              label=${localizeTerm(
                                this,
                                "merchelloOrders_percentOfRemainingAriaLabel",
                                "%0%% of remaining refundable amount",
                                pct,
                              )}
                              compact
                              ?disabled=${this._isSaving || this._isPreviewing}
                              @click=${() => this._previewRefund(payment.id, pct)}
                            >
                              ${localizeTerm(this, "merchelloOrders_percentOfRemaining", "%0%% of remaining", pct)}
                            </uui-button>
                          `
                        )
                      : nothing}
                  </div>
                </uui-form-layout-item>

                <uui-form-layout-item>
                  <uui-label slot="label" for="reason" required>
                    ${localizeTerm(this, "merchelloOrders_reasonForRefundLabel", "Reason for Refund")}
                  </uui-label>
                  <uui-textarea
                    id="reason"
                    label=${localizeTerm(this, "merchelloOrders_reasonForRefundAriaLabel", "Reason for refund")}
                    .value=${this._reason}
                    maxlength="1000"
                    placeholder=${localizeTerm(
                      this,
                      "merchelloOrders_reasonForRefundPlaceholder",
                      "Enter the reason for this refund...",
                    )}
                    ?disabled=${this._isSaving}
                    required
                    @input=${(e: Event) => {
                      this._reason = (e.target as HTMLTextAreaElement).value;
                      this._errorMessage = null;
                    }}
                  ></uui-textarea>
                  <div
                    class="reason-presets"
                    aria-label=${localizeTerm(this, "merchelloOrders_quickRefundReasonsLabel", "Quick refund reasons")}
                  >
                    ${this._getRefundReasonPresets().map(
                      (preset) => html`
                        <uui-button
                          type="button"
                          look="secondary"
                          compact
                          label=${preset}
                          ?disabled=${this._isSaving}
                          @click=${() => {
                            this._reason = preset;
                            this._errorMessage = null;
                          }}
                        >
                          ${preset}
                        </uui-button>
                      `,
                    )}
                  </div>
                </uui-form-layout-item>

                ${this._hasProviderAlias
                  ? html`
                      ${!this._canRefundViaProvider
                        ? html`
                            <div class="provider-warning" role="status">
                              <uui-icon name="icon-alert"></uui-icon>
                              <div class="warning-content">
                                <strong>
                                  ${localizeTerm(
                                    this,
                                    "merchelloOrders_providerRefundUnavailableHeading",
                                    "Provider refund not available",
                                  )}
                                </strong>
                                <p>
                                  ${payment.cannotRefundViaProviderReason ||
                                  localizeTerm(
                                    this,
                                    "merchelloOrders_providerRefundUnavailableDefault",
                                    "This payment provider cannot process automatic refunds.",
                                  )}
                                </p>
                              </div>
                            </div>
                          `
                        : nothing}
                      <div class="form-field checkbox-field">
                        <uui-checkbox
                          id="isManualRefund"
                          label=${manualRefundCheckboxLabel}
                          ?checked=${this._isManualRefund}
                          ?disabled=${!this._canRefundViaProvider || this._isSaving}
                          @change=${(e: Event) => this._handleManualRefundToggle((e.target as HTMLInputElement).checked)}
                        >
                          ${manualRefundCheckboxLabel}
                        </uui-checkbox>
                        <p class="field-description">
                          ${this._canRefundViaProvider
                            ? this._isManualRefund
                              ? localizeTerm(
                                  this,
                                  "merchelloOrders_manualRefundLedgerOnlyWithProvider",
                                  "Records a ledger-only manual refund. No money will be transferred via %0%.",
                                  payment.paymentProviderAlias,
                                )
                              : localizeTerm(
                                  this,
                                  "merchelloOrders_refundDirectlyViaProvider",
                                  "Refunds %0% directly via %1%.",
                                  formatCurrency(Math.max(0, this._amount), payment.currencyCode, payment.currencySymbol),
                                  payment.paymentProviderAlias,
                                )
                            : localizeTerm(
                                this,
                                "merchelloOrders_manualRefundProcessExternally",
                                "Records a manual refund only. You must process the actual refund directly with %0%.",
                                payment.paymentProviderAlias,
                              )}
                        </p>
                      </div>
                    `
                  : html`
                      <p class="manual-only-note">
                        ${localizeTerm(
                          this,
                          "merchelloOrders_manualRefundLedgerOnly",
                          "Records a ledger-only manual refund. No automatic funds transfer is triggered.",
                        )}
                      </p>
                    `}
              </form>
            </uui-form>
          </uui-box>
        </div>

        <uui-button
          slot="actions"
          label=${cancelLabel}
          look="secondary"
          @click=${this._handleCancel}
          ?disabled=${this._isSaving}
        >
          ${cancelLabel}
        </uui-button>
        <uui-button
          slot="actions"
          type="submit"
          form=${REFUND_FORM_ID}
          label=${submitLabel}
          look="primary"
          color="danger"
          ?disabled=${this._hasUnconfirmedRefund || this._isSaving || this._isPreviewing || this._isPreviewPending || !Number.isFinite(this._amount) || this._amount <= 0 || exceedsRefundable || isRefundLimitExceeded || !this._reason.trim()}
        >
          ${this._isSaving ? html`<uui-loader-circle></uui-loader-circle>` : nothing}
          ${submitLabel}
        </uui-button>
      </umb-body-layout>
    `;
  }

  static override readonly styles = [
    modalLayoutStyles,
    css`
    :host {
      display: block;
    }

    .error-message {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
      padding: var(--uui-size-space-3);
      background: var(--uui-color-danger-standalone);
      color: var(--uui-color-danger-contrast);
      border-radius: var(--uui-border-radius);
      margin-bottom: var(--uui-size-space-4);
    }

    .unconfirmed-intro {
      margin-top: 0;
    }

    .unconfirmed-refund {
      display: flex;
      flex-direction: column;
      align-items: flex-start;
      gap: var(--uui-size-space-3);
    }

    .unconfirmed-refund + .unconfirmed-refund {
      margin-top: var(--uui-size-space-5);
    }

    .unconfirmed-refund uui-select {
      width: 100%;
    }

    uui-box[hidden] {
      display: none;
    }

    .suggested-amount-info {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
      padding: var(--uui-size-space-3);
      background: color-mix(in srgb, var(--uui-color-warning) 14%, var(--uui-color-surface));
      color: var(--uui-color-text);
      border: 1px solid var(--merchello-color-warning-status-background, #8a6500);
      border-inline-start: 4px solid var(--merchello-color-warning-status-background, #8a6500);
      border-radius: var(--uui-border-radius);
      margin-bottom: var(--uui-size-space-4);
      font-size: 0.875rem;
    }

    .suggested-amount-info uui-icon {
      color: var(--merchello-color-warning-status-background, #8a6500);
      flex-shrink: 0;
    }

    .payment-info {
      background: var(--uui-color-surface-alt);
      border-radius: var(--uui-border-radius);
      padding: var(--uui-size-space-4);
      margin-bottom: var(--uui-size-space-5);
    }

    .payment-info h3 {
      margin: 0 0 var(--uui-size-space-3) 0;
      font-size: 0.875rem;
      font-weight: 600;
      text-transform: uppercase;
      color: var(--uui-color-text-alt);
    }

    .info-row {
      display: flex;
      justify-content: space-between;
      padding: var(--uui-size-space-1) 0;
      font-size: 0.875rem;
    }

    .info-row.highlight {
      margin-top: var(--uui-size-space-2);
      padding-top: var(--uui-size-space-2);
      border-top: 1px solid var(--uui-color-border);
    }

    .info-row.charged-back-row {
      color: var(--uui-color-danger);
      font-weight: 500;
    }

    .mono {
      font-family: monospace;
      font-size: 0.75rem;
    }

    .full-refund-only {
      color: var(--merchello-color-warning-status-background, #8a6500);
      font-size: 0.75rem;
      font-weight: 500;
      font-style: italic;
    }

    .field-error {
      margin-top: var(--uui-size-space-1);
      color: var(--uui-color-danger);
      font-size: 0.8125rem;
    }

    .manual-only-note {
      margin: var(--uui-size-space-2) 0 0 0;
      font-size: 0.8125rem;
      color: var(--uui-color-text-alt);
    }

    .form-field {
      margin-bottom: var(--uui-size-space-4);
    }

    .form-field label {
      display: block;
      font-weight: 600;
      margin-bottom: var(--uui-size-space-1);
    }

    .amount-buttons {
      display: flex;
      gap: var(--uui-size-space-2);
      margin-top: var(--uui-size-space-2);
      flex-wrap: wrap;
    }

    .reason-presets {
      display: flex;
      gap: var(--uui-size-space-1);
      margin-top: var(--uui-size-space-2);
      flex-wrap: wrap;
    }

    .checkbox-field .field-description {
      margin: var(--uui-size-space-1) 0 0 var(--uui-size-space-5);
      font-size: 0.75rem;
      color: var(--uui-color-text-alt);
    }

    .checkbox-field uui-checkbox[disabled] {
      opacity: 0.7;
    }

    .provider-warning {
      display: flex;
      align-items: flex-start;
      gap: var(--uui-size-space-2);
      padding: var(--uui-size-space-3);
      background: color-mix(in srgb, var(--uui-color-warning) 14%, var(--uui-color-surface));
      color: var(--uui-color-text);
      border: 1px solid var(--merchello-color-warning-status-background, #8a6500);
      border-inline-start: 4px solid var(--merchello-color-warning-status-background, #8a6500);
      border-radius: var(--uui-border-radius);
      margin-bottom: var(--uui-size-space-4);
    }

    .provider-warning uui-icon {
      color: var(--merchello-color-warning-status-background, #8a6500);
      flex-shrink: 0;
    }

    .provider-warning .warning-content {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-1);
    }

    .provider-warning .warning-content strong {
      font-weight: 600;
    }

    .provider-warning .warning-content p {
      margin: 0;
      font-size: 0.875rem;
    }

    uui-input,
    uui-textarea {
      width: 100%;
    }

    [slot="actions"] {
      display: flex;
      gap: var(--uui-size-space-2);
      justify-content: flex-end;
    }
  `,
  ];
}

export default MerchelloRefundModalElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-refund-modal": MerchelloRefundModalElement;
  }
}

