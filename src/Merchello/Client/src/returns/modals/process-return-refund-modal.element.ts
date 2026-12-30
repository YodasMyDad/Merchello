import { html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import {
  UMB_CONFIRM_MODAL,
  UMB_MODAL_MANAGER_CONTEXT,
  UmbModalBaseElement,
} from "@umbraco-cms/backoffice/modal";
import type { UmbModalManagerContext } from "@umbraco-cms/backoffice/modal";
import type { PropertyValues } from "@umbraco-cms/backoffice/external/lit";
import { MerchelloApi } from "@api/merchello-api.js";
import type { OrderListItemDto } from "@orders/types/order.types.js";
import {
  formatCurrency,
  formatShortDate,
  getCurrencyDecimalPlaces,
  getCurrencyStep,
} from "@shared/utils/formatting.js";
import { modalLayoutStyles } from "@shared/styles/modal-layout.styles.js";
import { localizeTerm } from "@localization/utils/localize.js";
import {
  ReturnRefundPartStatus,
  ReturnType,
  UnconfirmedRefundAction,
  type ProcessReturnRefundDto,
  type ReturnDetailDto,
  type ReturnRefundDto,
  type ReturnRefundPreviewDto,
} from "@returns/types/return.types.js";
import "@returns/components/return-refunds.element.js";
import type {
  ProcessReturnRefundModalData,
  ProcessReturnRefundModalValue,
  ProcessReturnRefundResponse,
} from "@returns/modals/process-return-refund-modal.token.js";

function roundCurrency(amount: number, currencyCode?: string): number {
  const decimals = getCurrencyDecimalPlaces(currencyCode);
  const factor = Math.pow(10, decimals);
  return Math.round((amount + Number.EPSILON) * factor) / factor;
}

@customElement("merchello-process-return-refund-modal")
export class MerchelloProcessReturnRefundModalElement extends UmbModalBaseElement<
  ProcessReturnRefundModalData,
  ProcessReturnRefundModalValue
> {
  @state() private _reloadedData: ReturnDetailDto | null = null;
  @state() private _refundActions: Record<number, UnconfirmedRefundAction> = {};
  @state() private _returnType: ReturnType = ReturnType.Refund;
  /** Empty means every payment, the one with the most left to refund first. */
  @state() private _paymentId = "";
  @state() private _giftCardId = "";
  @state() private _restockingFeeInput = "0";
  @state() private _defaultRestockingFeeApplied = false;
  @state() private _overrideAmountInput = "";
  @state() private _includeExchangeDifference = false;
  @state() private _exchangeDifferenceDestination: "payment" | "storeCredit" = "payment";
  @state() private _isManualRefund = false;
  @state() private _reason = "";
  @state() private _staffNotes = "";
  @state() private _exchangeInvoiceId: string | null = null;
  @state() private _exchangeInvoiceLabel = "";
  @state() private _exchangeSearch = "";
  @state() private _exchangeResults: OrderListItemDto[] = [];
  @state() private _isSearchingExchange = false;
  @state() private _isSaving = false;
  @state() private _errorMessage: string | null = null;
  /** What the server would refund now. Null while it is not known. */
  @state() private _preview: ReturnRefundPreviewDto | null = null;
  @state() private _previewError: string | null = null;
  @state() private _isManualPartPaid = false;

  #exchangeSearchTimer: number | null = null;
  #exchangeSearchRequestId = 0;
  #modalManager?: UmbModalManagerContext;
  #previewTimer: number | null = null;
  #previewKey = "";

  constructor() {
    super();
    this.consumeContext(UMB_MODAL_MANAGER_CONTEXT, (ctx) => {
      this.#modalManager = ctx;
    });
  }

  override connectedCallback(): void {
    super.connectedCallback();
    const ret = this._returnData;
    if (!ret) return;

    this._returnType = ret.returnType;
    this._staffNotes = ret.staffNotes ?? "";
    this._exchangeInvoiceId = ret.exchangeInvoiceId ?? null;
    this._exchangeInvoiceLabel = ret.exchangeInvoiceNumber ?? "";

    const itemsTotal = this._getItemsTotal();
    if (ret.restockingFee > 0) {
      this._restockingFeeInput = String(ret.restockingFee);
      this._defaultRestockingFeeApplied = false;
    } else if ((ret.defaultRestockingFeePercentage ?? 0) > 0 && itemsTotal > 0) {
      const calculatedFee = roundCurrency(
        itemsTotal * (ret.defaultRestockingFeePercentage! / 100),
        ret.currencyCode,
      );
      this._restockingFeeInput = String(calculatedFee);
      this._defaultRestockingFeeApplied = true;
    } else {
      this._restockingFeeInput = "0";
      this._defaultRestockingFeeApplied = false;
    }

    this._paymentId = ret.refundablePayments.length === 1 && !this._isResume() ? ret.refundablePayments[0].paymentId : "";

    // Default to existing reloadable store credit card if one exists
    const preferredCard = (ret.customerStoreCreditCards ?? []).find((c) => c.isReloadable);
    if (preferredCard) {
      this._giftCardId = preferredCard.id;
    }
  }

  protected override updated(changed: PropertyValues): void {
    super.updated(changed);
    this._schedulePreview();
  }

  override disconnectedCallback(): void {
    if (this.#previewTimer) {
      window.clearTimeout(this.#previewTimer);
      this.#previewTimer = null;
    }
    if (this.#exchangeSearchTimer) {
      window.clearTimeout(this.#exchangeSearchTimer);
      this.#exchangeSearchTimer = null;
    }
    super.disconnectedCallback();
  }

  private get _returnData(): ReturnDetailDto | undefined {
    return this._reloadedData ?? this.data?.returnData;
  }

  /** An earlier attempt refunded a part, or got no clear answer: only the rest is refunded now. */
  private _isResume(): boolean {
    const ret = this._returnData;
    return Boolean(ret && ((ret.openRefundAmount ?? 0) > 0 || ret.hasUnconfirmedRefund));
  }

  private _getUnconfirmedRefunds(): ReturnRefundDto[] {
    return (this._returnData?.refunds ?? []).filter((r) => r.status === ReturnRefundPartStatus.Unconfirmed);
  }

  /** Undefined when staff have to choose first, because sending it again could pay it twice. */
  private _getRefundAction(refund: ReturnRefundDto): UnconfirmedRefundAction | undefined {
    return this._refundActions[refund.number] ?? (refund.canSendAgain ? UnconfirmedRefundAction.SendAgain : undefined);
  }

  private _hasUnansweredRefund(): boolean {
    return this._getUnconfirmedRefunds().some((r) => this._getRefundAction(r) === undefined);
  }

  private _getSelectedPayments(): ReturnDetailDto["refundablePayments"] {
    const payments = this._returnData?.refundablePayments ?? [];
    return this._paymentId ? payments.filter((p) => p.paymentId === this._paymentId) : payments;
  }

  private _createRequest(): ProcessReturnRefundDto {
    const isEvenExchange = this._isEvenExchange();
    const overrideRaw = this._overrideAmountInput.trim();
    const overrideRefundAmount = isEvenExchange
      ? 0
      : overrideRaw !== "" && Number.isFinite(Number(overrideRaw))
        ? Number(overrideRaw)
        : null;

    if (this._isResume()) {
      return {
        paymentId: this._paymentId || null,
        overrideRefundAmount,
        isManualRefund: this._isManualRefund,
        unconfirmedRefunds: this._getUnconfirmedRefunds().map((r) => ({
          number: r.number,
          action: this._getRefundAction(r) ?? UnconfirmedRefundAction.SendAgain,
        })),
      };
    }

    const requiresPayment = this._requiresPaymentSettlement();
    const exchangeGiftCardId = this._isExchangeStoreCredit()
      ? this._giftCardId || this._returnData?.customerStoreCreditCards?.[0]?.id || null
      : null;
    return {
      returnTypeOverride: this._returnType,
      paymentId: requiresPayment ? this._paymentId || null : null,
      giftCardId: this._returnType === ReturnType.StoreCredit ? this._giftCardId || null : exchangeGiftCardId,
      exchangeInvoiceId: this._returnType === ReturnType.Exchange ? this._exchangeInvoiceId : null,
      ...(!isEvenExchange && this._isOverrideActive() ? {} : { restockingFee: isEvenExchange ? 0 : this._getRestockingFee() }),
      overrideRefundAmount,
      isManualRefund: requiresPayment ? this._isManualRefund : false,
    };
  }

  /** The server divides a refund over the payments, so only it knows which part staff have to pay back by hand. */
  private _needsPreview(): boolean {
    return (
      this._requiresPaymentSettlement() &&
      !this._isManualRefund &&
      this._getCalculatedNetAmount() > 0 &&
      this._getCeilingValidationMessage() === null &&
      !this._hasUnansweredRefund() &&
      (this._isResume() || (this._returnData?.refundablePayments.length ?? 0) > 0)
    );
  }

  private _schedulePreview(): void {
    const key = this._needsPreview() ? JSON.stringify(this._createRequest()) : "none";
    if (key === this.#previewKey || this._isSaving) return;
    const isFirst = this.#previewKey === "";
    this.#previewKey = key;
    this._preview = null;
    this._previewError = null;
    this._isManualPartPaid = false;
    if (this.#previewTimer) {
      window.clearTimeout(this.#previewTimer);
      this.#previewTimer = null;
    }
    if (key === "none") return;
    if (isFirst) {
      void this._loadPreview(key);
      return;
    }
    this.#previewTimer = window.setTimeout(() => {
      this.#previewTimer = null;
      void this._loadPreview(key);
    }, 300);
  }

  private async _loadPreview(key: string): Promise<void> {
    const ret = this._returnData;
    if (!ret) return;
    const { data, error } = await MerchelloApi.previewReturnRefund(ret.id, this._createRequest());
    if (!this.isConnected || key !== this.#previewKey) return;
    this._preview = data ?? null;
    this._previewError = data ? null : (error?.message ?? this._getFailedMessage());
  }

  private _getFailedMessage(): string {
    return localizeTerm(this, "merchelloReturns_failedToProcessRefund", "Failed to process return settlement.");
  }

  private _getGatewayPaymentLabel(preview: ReturnRefundPreviewDto): string {
    const labels = new Map(preview.parts.filter((p) => !p.isManual).map((p) => [p.paymentId, p.paymentMethod]));
    if (labels.size !== 1) {
      return localizeTerm(this, "merchelloReturns_allPayments", "the payments of this order");
    }
    return [...labels.values()][0] || localizeTerm(this, "merchelloReturns_paymentLabel", "Payment");
  }

  private _getManualPartNote(preview: ReturnRefundPreviewDto): string {
    return localizeTerm(
      this,
      "merchelloReturns_manualPartNote",
      "No payment gateway can refund %0% of this. Pay it back by hand.",
      preview.formattedManualAmount,
    );
  }

  private _getItemsTotal(): number {
    const ret = this._returnData;
    if (!ret) return 0;
    return ret.lineItems.reduce((sum, li) => sum + li.refundAmount, 0);
  }

  private _getRestockingFee(): number {
    const parsed = Number(this._restockingFeeInput);
    return Number.isFinite(parsed) && parsed >= 0 ? parsed : 0;
  }

  private _isOverrideActive(): boolean {
    const raw = this._overrideAmountInput.trim();
    return raw !== "" && Number.isFinite(Number(raw));
  }

  private _isExchangeStoreCredit(): boolean {
    const cards = this._returnData?.customerStoreCreditCards ?? [];
    return (
      this._returnType === ReturnType.Exchange &&
      this._includeExchangeDifference &&
      this._exchangeDifferenceDestination === "storeCredit" &&
      cards.length > 0
    );
  }

  private _requiresPaymentSettlement(): boolean {
    return (
      this._isResume() ||
      this._returnType === ReturnType.Refund ||
      (this._returnType === ReturnType.Exchange &&
        this._includeExchangeDifference &&
        !this._isExchangeStoreCredit())
    );
  }

  private _isEvenExchange(): boolean {
    return !this._isResume() && this._returnType === ReturnType.Exchange && !this._includeExchangeDifference;
  }

  private _getCalculatedNetAmount(): number {
    const ret = this._returnData;
    if (this._isEvenExchange()) {
      return 0;
    }

    if (this._isOverrideActive()) {
      const overrideVal = Number(this._overrideAmountInput.trim());
      if (Number.isFinite(overrideVal) && overrideVal >= 0) {
        return roundCurrency(overrideVal, ret?.currencyCode);
      }
    }
    if (ret && this._isResume()) {
      const open = ret.openRefundAmount ?? 0;
      return roundCurrency(open > 0 ? (ret.refundedAmount ?? 0) + open : ret.refundAmount, ret.currencyCode);
    }
    return roundCurrency(Math.max(0, this._getItemsTotal() - this._getRestockingFee()), ret?.currencyCode);
  }

  private _getCeilingValidationMessage(): string | null {
    const ret = this._returnData;
    // The server knows what an unconfirmed refund leaves
    if (!ret || this._isResume() || this._isEvenExchange()) return null;

    const netAmount = this._getCalculatedNetAmount();
    if (
      ret.remainingUnsettledInvoiceAmount !== undefined &&
      netAmount > ret.remainingUnsettledInvoiceAmount
    ) {
      return localizeTerm(
        this,
        "merchelloReturns_amountExceedsUnsettledCeiling",
        "Settlement amount (%0%) exceeds the remaining unsettled invoice balance (%1%).",
        formatCurrency(netAmount, ret.currencyCode, ret.currencySymbol),
        ret.formattedRemainingUnsettledInvoiceAmount ||
          formatCurrency(ret.remainingUnsettledInvoiceAmount, ret.currencyCode, ret.currencySymbol),
      );
    }

    const requiresPayment = this._requiresPaymentSettlement();
    if (requiresPayment) {
      const selectedPayment = ret.refundablePayments.find((p) => p.paymentId === this._paymentId);
      if (selectedPayment && netAmount > selectedPayment.refundableAmount) {
        return localizeTerm(
          this,
          "merchelloReturns_amountExceedsPaymentRefundable",
          "Settlement amount (%0%) exceeds the selected payment's remaining refundable balance (%1%).",
          formatCurrency(netAmount, ret.currencyCode, ret.currencySymbol),
          selectedPayment.formattedRefundableAmount,
        );
      }
    }

    return null;
  }

  private _handleExchangeSearchInput(e: Event): void {
    const val = (e.target as HTMLInputElement).value;
    this._exchangeSearch = val;
    if (this.#exchangeSearchTimer) {
      window.clearTimeout(this.#exchangeSearchTimer);
      this.#exchangeSearchTimer = null;
    }
    if (!val.trim()) {
      this.#exchangeSearchRequestId++;
      this._isSearchingExchange = false;
      this._exchangeResults = [];
      return;
    }
    this.#exchangeSearchTimer = window.setTimeout(() => {
      this.#exchangeSearchTimer = null;
      void this._searchExchangeOrders(val);
    }, 250);
  }

  private async _searchExchangeOrders(query: string): Promise<void> {
    const ret = this._returnData;
    const requestId = ++this.#exchangeSearchRequestId;
    this._isSearchingExchange = true;
    const { data } = await MerchelloApi.getOrders({
      search: query.trim(),
      page: 1,
      pageSize: 8,
      sortBy: "date",
      sortDir: "desc",
    });
    if (!this.isConnected || requestId !== this.#exchangeSearchRequestId) return;
    this._isSearchingExchange = false;
    this._exchangeResults = (data?.items ?? []).filter((o) => o.id !== ret?.invoiceId && !o.isCancelled);
  }

  private _selectExchangeOrder(order: OrderListItemDto): void {
    this._exchangeInvoiceId = order.id;
    this._exchangeInvoiceLabel = `${order.invoiceNumber} — ${order.customerName}`;
    this._exchangeSearch = "";
    this._exchangeResults = [];
  }

  private _clearExchangeOrder(): void {
    this._exchangeInvoiceId = null;
    this._exchangeInvoiceLabel = "";
  }

  /** Shows why it failed, with the latest refunds: a part may have been refunded, or a colleague may have answered. */
  private async _showFailure(message?: string): Promise<void> {
    const ret = this._returnData;
    if (!ret) return;
    this._isSaving = true;
    const { data: reloaded } = await MerchelloApi.getReturn(ret.id);
    if (!this.isConnected) return;
    this._isSaving = false;
    if (reloaded && JSON.stringify(reloaded.refunds ?? []) !== JSON.stringify(ret.refunds ?? [])) {
      this._refundActions = {};
      this._paymentId = "";
      this._overrideAmountInput = "";
      this._isManualRefund = false;
    }
    if (reloaded) this._reloadedData = reloaded;
    this.#previewKey = "";
    this._errorMessage = message || this._getFailedMessage();
  }

  private async _handleSubmit(e: Event): Promise<void> {
    e.preventDefault();
    const ret = this._returnData;
    if (this._isSaving || !ret) return;

    const request = this._createRequest();
    if ((request.overrideRefundAmount ?? 0) < 0) {
      this._errorMessage = localizeTerm(
        this,
        "merchelloReturns_negativeRefundError",
        "Refund amount cannot be negative.",
      );
      return;
    }

    const ceilingError = this._getCeilingValidationMessage();
    if (ceilingError) {
      this._errorMessage = ceilingError;
      return;
    }

    if (this._requiresPaymentSettlement() && ret.refundablePayments.length === 0 && !this._isResume()) {
      this._errorMessage = localizeTerm(
        this,
        "merchelloReturns_noRefundablePaymentsError",
        "No refundable captured payment is available on this order. Choose Store Credit or Exchange instead.",
      );
      return;
    }

    if (this._hasUnansweredRefund()) {
      this._errorMessage = this._getChooseLabel();
      return;
    }

    let manualAmountPaid: number | null = null;
    if (this._needsPreview()) {
      const shown = this._preview;
      this._isSaving = true;
      const { data: preview, error: previewError } = await MerchelloApi.previewReturnRefund(ret.id, request);
      if (!this.isConnected) return;
      this._isSaving = false;
      this._preview = preview ?? null;
      if (!preview) {
        await this._showFailure(previewError?.message);
        return;
      }
      if (preview.manualAmount > 0 && preview.manualAmount !== shown?.manualAmount) {
        // Staff have to see what they must pay by hand before anything is sent
        this._isManualPartPaid = false;
        return;
      }
      manualAmountPaid = this._isManualPartPaid && preview.manualAmount > 0 ? preview.manualAmount : null;
      if (preview.automaticAmount > 0 && !(await this._confirmGatewayRefund(preview))) return;
    }

    this._isSaving = true;
    this._errorMessage = null;

    const refund = MerchelloApi.processReturnRefund(ret.id, {
      ...request,
      ...(manualAmountPaid === null ? {} : { manualAmountPaid }),
      reason: this._reason.trim() || null,
      staffNotes: this._staffNotes.trim() || null,
    }).then(
      ({ data, error }): ProcessReturnRefundResponse =>
        error || !data ? { errorMessage: error?.message || this._getFailedMessage() } : { returnData: data },
    );
    this.data?.onRequest?.(refund);
    const { returnData, errorMessage } = await refund;

    if (!this.isConnected) return;

    if (!returnData) {
      await this._showFailure(errorMessage);
      return;
    }

    this._isSaving = false;
    this.value = { processed: true, returnData };
    this.modalContext?.submit();
  }

  private async _confirmGatewayRefund(preview: ReturnRefundPreviewDto): Promise<boolean> {
    if (!this.#modalManager) return true;
    const content = localizeTerm(
      this,
      "merchelloReturns_confirmGatewayRefundContent",
      "Issue %0% refund via %1%? This sends funds immediately and cannot be undone.",
      preview.formattedAutomaticAmount,
      this._getGatewayPaymentLabel(preview),
    );
    const confirmModal = this.#modalManager.open(this, UMB_CONFIRM_MODAL, {
      data: {
        headline: localizeTerm(this, "merchelloReturns_confirmGatewayRefundHeadline", "Confirm Live Refund"),
        content: preview.manualAmount > 0 ? `${content} ${this._getManualPartNote(preview)}` : content,
        confirmLabel: localizeTerm(this, "merchelloReturns_confirmGatewayRefundButton", "Issue Refund"),
        color: "warning",
      },
    });

    try {
      await confirmModal.onSubmit();
    } catch {
      return false;
    }
    return this.isConnected;
  }

  private _handleCancel(): void {
    if (this._reloadedData) {
      this.value = { processed: false, returnData: this._reloadedData };
      this.modalContext?.submit();
      return;
    }
    this.modalContext?.reject();
  }

  private _getChooseLabel(): string {
    return localizeTerm(this, "merchelloReturns_unconfirmedChoose", "Choose what the payment gateway shows");
  }

  private _renderManualPart(preview: ReturnRefundPreviewDto) {
    const label = localizeTerm(
      this,
      "merchelloReturns_manualPartConfirm",
      "I have paid back %0% by hand",
      preview.formattedManualAmount,
    );
    return html`
      <div class="manual-part" role="group" aria-labelledby="manual-part-note">
        <p id="manual-part-note"><strong>${this._getManualPartNote(preview)}</strong></p>
        <ul>
          ${preview.parts
            .filter((p) => p.isManual)
            .map(
              (p) => html`
                <li>
                  <span>
                    ${p.paymentMethod || localizeTerm(this, "merchelloReturns_paymentLabel", "Payment")}
                    ${p.paymentTransactionId ? html`<code>${p.paymentTransactionId}</code>` : nothing}
                  </span>
                  <span class="tabular">${p.formattedAmount}</span>
                </li>
              `,
            )}
        </ul>
        <uui-checkbox
          id="manual-part-paid"
          label=${label}
          ?checked=${this._isManualPartPaid}
          @change=${(e: Event) => (this._isManualPartPaid = (e.target as HTMLInputElement).checked)}
        >
          ${label}
        </uui-checkbox>
        <p class="hint">
          ${localizeTerm(
            this,
            "merchelloReturns_manualPartHint",
            "Until you confirm this, the return stays open and shows what is still owed.",
          )}
        </p>
      </div>
    `;
  }

  private _renderUnconfirmedRefund(refund: ReturnRefundDto) {
    const label = localizeTerm(
      this,
      "merchelloReturns_unconfirmedRefundQuestion",
      "Refund of %0% to %1%: what does the payment gateway show?",
      refund.formattedAmount,
      refund.paymentMethod || localizeTerm(this, "merchelloReturns_paymentLabel", "Payment"),
    );
    const action = this._getRefundAction(refund);
    const options = [
      refund.canSendAgain
        ? {
            name: localizeTerm(this, "merchelloReturns_unconfirmedSendAgain", "Not sure: send the same refund again"),
            value: String(UnconfirmedRefundAction.SendAgain),
            selected: action === UnconfirmedRefundAction.SendAgain,
          }
        : { name: this._getChooseLabel(), value: "", selected: action === undefined },
      {
        name: localizeTerm(this, "merchelloReturns_unconfirmedRecord", "It was refunded: only record it"),
        value: String(UnconfirmedRefundAction.RecordAsRefunded),
        selected: action === UnconfirmedRefundAction.RecordAsRefunded,
      },
      {
        name: localizeTerm(this, "merchelloReturns_unconfirmedNotMade", "It was not refunded: make a new refund"),
        value: String(UnconfirmedRefundAction.TreatAsNotRefunded),
        selected: action === UnconfirmedRefundAction.TreatAsNotRefunded,
      },
    ];
    return html`
      <uui-form-layout-item>
        <uui-label slot="label" for="unconfirmed-refund-${refund.number}">${label}</uui-label>
        ${refund.paymentTransactionId ? html`<code slot="description">${refund.paymentTransactionId}</code>` : nothing}
        <uui-select
          id="unconfirmed-refund-${refund.number}"
          label=${label}
          .options=${options}
          @change=${(e: Event) => {
            const value = (e.target as HTMLSelectElement).value;
            const { [refund.number]: _previous, ...others } = this._refundActions;
            this._refundActions =
              value === "" ? others : { ...others, [refund.number]: Number(value) as UnconfirmedRefundAction };
            this._errorMessage = null;
          }}
        ></uui-select>
      </uui-form-layout-item>
    `;
  }

  override render() {
    const ret = this._returnData;
    if (!ret) return nothing;

    const headline = localizeTerm(
      this,
      "merchelloReturns_processSettlementHeadline",
      "Settle Return %0%",
      ret.rmaNumber,
    );

    const resolutionOptions = [
      {
        name: localizeTerm(this, "merchelloReturns_typeRefund", "Refund to original payment"),
        value: String(ReturnType.Refund),
        selected: this._returnType === ReturnType.Refund,
      },
      {
        name: localizeTerm(this, "merchelloReturns_typeStoreCredit", "Store Credit (Gift Card)"),
        value: String(ReturnType.StoreCredit),
        selected: this._returnType === ReturnType.StoreCredit,
      },
      {
        name: localizeTerm(this, "merchelloReturns_typeExchange", "Exchange"),
        value: String(ReturnType.Exchange),
        selected: this._returnType === ReturnType.Exchange,
      },
    ];

    const isResume = this._isResume();
    const paymentOptions = [
      ...(ret.refundablePayments.length > 1 || (isResume && ret.refundablePayments.length > 0)
        ? [
            {
              name: localizeTerm(this, "merchelloReturns_allPaymentsOption", "All payments, largest first"),
              value: "",
              selected: this._paymentId === "",
            },
          ]
        : []),
      ...ret.refundablePayments.map((p) => ({
      name: `${p.paymentMethod || p.providerAlias || localizeTerm(this, "merchelloReturns_paymentLabel", "Payment")} — ${p.formattedRefundableAmount}${p.transactionId ? ` (${p.transactionId})` : ""}`,
        value: p.paymentId,
        selected: p.paymentId === this._paymentId,
      })),
    ];

    const storeCreditCardOptions = [
      {
        name: localizeTerm(this, "merchelloReturns_createNewStoreCreditOption", "Issue a new Store Credit gift card"),
        value: "",
        selected: this._giftCardId === "",
      },
      ...(ret.customerStoreCreditCards ?? []).map((card) => ({
        name: `${card.maskedCode} (${card.formattedBalance})`,
        value: card.id,
        selected: card.id === this._giftCardId,
      })),
    ];

    const itemsTotal = this._getItemsTotal();
    const isEvenExchange = this._isEvenExchange();
    const isOverrideActive = !isEvenExchange && this._isOverrideActive();
    const restockingFee = isEvenExchange ? 0 : this._getRestockingFee();
    const netAmount = this._getCalculatedNetAmount();
    const customerStoreCreditCards = ret.customerStoreCreditCards ?? [];
    const isExchangeStoreCredit = this._isExchangeStoreCredit();
    const showPaymentControls = this._requiresPaymentSettlement();
    const missingPaymentForRefund = showPaymentControls && paymentOptions.length === 0 && !isResume;
    const supportsAutomaticRefund = this._getSelectedPayments().some((p) => p.supportsAutomaticRefund);
    const exchangeDestinationOptions = [
      {
        name: localizeTerm(
          this,
          "merchelloReturns_exchangeDestinationPayment",
          "Refund to original payment method",
        ),
        value: "payment",
        selected: this._exchangeDifferenceDestination === "payment",
      },
      {
        name: localizeTerm(
          this,
          "merchelloReturns_exchangeDestinationStoreCredit",
          "Issue as Store Credit",
        ),
        value: "storeCredit",
        selected: this._exchangeDifferenceDestination === "storeCredit",
      },
    ];
    const exchangeStoreCreditCardOptions = customerStoreCreditCards.map((card, index) => ({
      name: `${card.maskedCode} (${card.formattedBalance})`,
      value: card.id,
      selected: this._giftCardId ? card.id === this._giftCardId : index === 0,
    }));
    const ceilingWarning = this._getCeilingValidationMessage();
    const currencyStep = getCurrencyStep(ret.currencyCode);
    const showStoreCurrencyEstimate =
      netAmount > 0 &&
      Boolean(ret.storeCurrencyCode) &&
      ret.storeCurrencyCode.toUpperCase() !== ret.currencyCode.toUpperCase() &&
      Boolean(ret.pricingExchangeRate && ret.pricingExchangeRate > 0);
    const estimatedStoreCurrencyAmount = showStoreCurrencyEstimate
      ? roundCurrency(netAmount * ret.pricingExchangeRate!, ret.storeCurrencyCode)
      : null;
    const resumeNote = localizeTerm(
      this,
      "merchelloReturns_refundUnfinishedNote",
      "This refund is not finished. What was refunded stays refunded, and only the rest is refunded now.",
    );

    return html`
      <umb-body-layout headline=${headline}>
        <div id="main">
          ${this._errorMessage
            ? html`<div class="error-banner" role="alert"><uui-icon name="icon-alert"></uui-icon><span>${this._errorMessage}</span></div>`
            : nothing}

          <div class="summary-card">
            ${isResume
              ? html`
                  <p class="resume-note">${resumeNote}</p>
                  <merchello-return-refunds .refunds=${ret.refunds ?? []}></merchello-return-refunds>
                  <div class="summary-row">
                    <span>${localizeTerm(this, "merchelloReturns_refundedSoFar", "Refunded so far")}</span>
                    <span class="tabular">${ret.formattedRefundedAmount}</span>
                  </div>
                `
              : html`
                  <div class="summary-row">
                    <span>${localizeTerm(this, "merchelloReturns_itemsSubtotalLabel", "Returned items subtotal")}</span>
                    <span class="tabular">${formatCurrency(itemsTotal, ret.currencyCode, ret.currencySymbol)}</span>
                  </div>
                  <div class="summary-row sub">
                    <span>
                      ${ret.pricesIncludeTax
                        ? localizeTerm(this, "merchelloReturns_taxInclusiveNote", "Prices include tax (post-discount)")
                        : localizeTerm(this, "merchelloReturns_taxExclusiveNote", "Tax included on refundable items (post-discount)")}
                    </span>
                  </div>
                  ${!isEvenExchange
                    ? isOverrideActive
                      ? html`
                          <div class="summary-row override-active-row">
                            <span class="override-badge">
                              ${localizeTerm(
                                this,
                                "merchelloReturns_overrideActiveNote",
                                "Custom override active — replaces calculated subtotal & restocking fee",
                              )}
                            </span>
                          </div>
                        `
                      : html`
                          <div class="summary-row">
                            <span>${localizeTerm(this, "merchelloReturns_restockingFeeLabel", "Restocking fee")}</span>
                            <span class="tabular">-${formatCurrency(restockingFee, ret.currencyCode, ret.currencySymbol)}</span>
                          </div>
                          ${this._defaultRestockingFeeApplied && (ret.defaultRestockingFeePercentage ?? 0) > 0
                            ? html`
                                <div class="summary-row sub">
                                  <span>
                                    ${localizeTerm(
                                      this,
                                      "merchelloReturns_defaultRestockingFeeApplied",
                                      "Pre-filled from store default (%0%%)",
                                      ret.defaultRestockingFeePercentage!,
                                    )}
                                  </span>
                                </div>
                              `
                            : nothing}
                        `
                    : nothing}
                `}
            <div class="summary-row total">
              <strong>${localizeTerm(this, "merchelloReturns_netSettlementAmount", "Net settlement amount")}</strong>
              <strong class="tabular">${formatCurrency(netAmount, ret.currencyCode, ret.currencySymbol)}</strong>
            </div>
            ${estimatedStoreCurrencyAmount !== null
              ? html`
                  <div class="summary-row sub">
                    <span>
                      ${localizeTerm(
                        this,
                        "merchelloReturns_estimatedStoreCurrencyEquivalent",
                        "Estimated store currency equivalent",
                      )}
                    </span>
                    <span class="tabular">
                      ${formatCurrency(estimatedStoreCurrencyAmount, ret.storeCurrencyCode, ret.storeCurrencySymbol)}
                    </span>
                  </div>
                `
              : nothing}
            ${ret.formattedRemainingUnsettledInvoiceAmount
              ? html`
                  <div class="summary-row sub">
                    <span>${localizeTerm(this, "merchelloReturns_remainingUnsettledInvoice", "Remaining unsettled invoice balance")}</span>
                    <span class="tabular">${ret.formattedRemainingUnsettledInvoiceAmount}</span>
                  </div>
                `
              : nothing}
          </div>

          ${ceilingWarning
            ? html`
                <div class="warning-banner" role="alert">
                  <uui-icon name="icon-alert"></uui-icon>
                  <span>${ceilingWarning}</span>
                </div>
              `
            : nothing}

          ${this._previewError && this._previewError !== this._errorMessage
            ? html`
                <div class="warning-banner" role="alert">
                  <uui-icon name="icon-alert"></uui-icon>
                  <span>${this._previewError}</span>
                </div>
              `
            : nothing}

          ${this._preview && this._preview.automaticAmount > 0
            ? html`
                <div class="warning-banner" role="status">
                  <uui-icon name="icon-alert"></uui-icon>
                  <span>
                    ${localizeTerm(
                      this,
                      "merchelloReturns_gatewayRefundWarning",
                      "This will immediately issue a live %0% refund via %1% and cannot be undone.",
                      this._preview.formattedAutomaticAmount,
                      this._getGatewayPaymentLabel(this._preview),
                    )}
                  </span>
                </div>
              `
            : nothing}

          ${this._preview && this._preview.manualAmount > 0 ? this._renderManualPart(this._preview) : nothing}

          <uui-box>
            <uui-form>
              <form id="process-return-refund-form" @submit=${this._handleSubmit}>
                ${isResume
                  ? this._getUnconfirmedRefunds().map((refund) => this._renderUnconfirmedRefund(refund))
                  : html`
                      <uui-form-layout-item>
                        <uui-label slot="label" for="settlement-type">
                          ${localizeTerm(this, "merchelloReturns_resolutionTypeLabel", "Resolution Type")}
                        </uui-label>
                        <uui-select
                          id="settlement-type"
                          label=${localizeTerm(this, "merchelloReturns_resolutionTypeLabel", "Resolution Type")}
                          .options=${resolutionOptions}
                          @change=${(e: Event) => {
                            this._returnType = Number((e.target as HTMLSelectElement).value) as ReturnType;
                            this._errorMessage = null;
                          }}
                        ></uui-select>
                      </uui-form-layout-item>
                    `}

                ${missingPaymentForRefund
                  ? html`
                      <div class="warning-banner" role="alert">
                        <uui-icon name="icon-alert"></uui-icon>
                        <span>
                          ${localizeTerm(
                            this,
                            "merchelloReturns_noRefundablePaymentsError",
                            "No refundable captured payment is available on this order. Choose Store Credit or Exchange instead.",
                          )}
                        </span>
                      </div>
                    `
                  : nothing}

                ${!isResume && this._returnType === ReturnType.StoreCredit
                  ? html`
                      <div class="info-banner">
                        <uui-icon name="icon-gift"></uui-icon>
                        <span>
                          ${localizeTerm(
                            this,
                            "merchelloReturns_storeCreditSettlementHint",
                            "Issues or tops up a reloadable store credit gift card for the net settlement amount and links it to this RMA.",
                          )}
                        </span>
                      </div>

                      <uui-form-layout-item>
                        <uui-label slot="label" for="store-credit-target">
                          ${localizeTerm(this, "merchelloReturns_targetStoreCreditLabel", "Target Store Credit Account")}
                        </uui-label>
                        <uui-select
                          id="store-credit-target"
                          label=${localizeTerm(this, "merchelloReturns_targetStoreCreditLabel", "Target Store Credit Account")}
                          .options=${storeCreditCardOptions}
                          @change=${(e: Event) => (this._giftCardId = (e.target as HTMLSelectElement).value)}
                        ></uui-select>
                      </uui-form-layout-item>
                    `
                  : nothing}

                ${!isResume && this._returnType === ReturnType.Exchange
                  ? html`
                      <div class="info-banner">
                        <uui-icon name="icon-sync"></uui-icon>
                        <span>
                          ${localizeTerm(
                            this,
                            "merchelloReturns_exchangeEvenSwapHint",
                            "Defaults to a zero-amount even exchange. Optionally link the replacement order or include a monetary difference below.",
                          )}
                        </span>
                      </div>

                      <uui-form-layout-item>
                        <uui-label slot="label" for="exchange-order-search">
                          ${localizeTerm(this, "merchelloReturns_linkExchangeOrderLabel", "Replacement Exchange Order (Optional)")}
                        </uui-label>
                        ${this._exchangeInvoiceId
                          ? html`
                              <div class="linked-order-chip">
                                <span>
                                  <strong>
                                    ${this._exchangeInvoiceLabel ||
                                    localizeTerm(this, "merchelloReturns_selectedExchangeOrderFallback", "Selected order")}
                                  </strong>
                                </span>
                                <uui-button
                                  compact
                                  look="secondary"
                                  label=${localizeTerm(this, "merchelloCommon_remove", "Remove")}
                                  @click=${this._clearExchangeOrder}
                                >
                                  <uui-icon name="icon-remove"></uui-icon>
                                </uui-button>
                              </div>
                            `
                          : html`
                              <uui-input
                                id="exchange-order-search"
                                type="search"
                                label=${localizeTerm(this, "merchelloReturns_linkExchangeOrderLabel", "Replacement Exchange Order (Optional)")}
                                placeholder=${localizeTerm(
                                  this,
                                  "merchelloReturns_searchExchangeOrderPlaceholder",
                                  "Search replacement order by invoice number or customer...",
                                )}
                                .value=${this._exchangeSearch}
                                @input=${this._handleExchangeSearchInput}
                              >
                                <uui-icon name="icon-search" slot="prepend"></uui-icon>
                              </uui-input>
                              ${this._isSearchingExchange
                                ? html`<div class="mini-loader"><uui-loader></uui-loader></div>`
                                : this._exchangeResults.length > 0
                                  ? html`
                                      <div class="exchange-results">
                                        ${this._exchangeResults.map(
                                          (order) => html`
                                            <button
                                              type="button"
                                              class="exchange-option"
                                              @click=${() => this._selectExchangeOrder(order)}
                                            >
                                              <span>
                                                <strong>${order.invoiceNumber}</strong> · ${order.customerName}
                                              </span>
                                              <span class="tabular">
                                                ${formatShortDate(order.dateCreated)} · ${formatCurrency(order.total, order.currencyCode, order.currencySymbol)}
                                              </span>
                                            </button>
                                          `,
                                        )}
                                      </div>
                                    `
                                  : nothing}
                            `}
                      </uui-form-layout-item>

                      <uui-form-layout-item>
                        <uui-checkbox
                          label=${localizeTerm(this, "merchelloReturns_includeExchangeDifference", "Include monetary refund difference")}
                          ?checked=${this._includeExchangeDifference}
                          @change=${(e: Event) => {
                            this._includeExchangeDifference = (e.target as HTMLInputElement).checked;
                            this._errorMessage = null;
                          }}
                        >
                          ${localizeTerm(this, "merchelloReturns_includeExchangeDifference", "Include monetary refund difference")}
                        </uui-checkbox>
                      </uui-form-layout-item>

                      ${this._includeExchangeDifference && customerStoreCreditCards.length > 0
                        ? html`
                            <uui-form-layout-item>
                              <uui-label slot="label" for="exchange-refund-destination">
                                ${localizeTerm(
                                  this,
                                  "merchelloReturns_exchangeDifferenceDestinationLabel",
                                  "Exchange Refund Destination",
                                )}
                              </uui-label>
                              <uui-select
                                id="exchange-refund-destination"
                                label=${localizeTerm(
                                  this,
                                  "merchelloReturns_exchangeDifferenceDestinationLabel",
                                  "Exchange Refund Destination",
                                )}
                                .options=${exchangeDestinationOptions}
                                @change=${(e: Event) => {
                                  const next = (e.target as HTMLSelectElement).value as "payment" | "storeCredit";
                                  this._exchangeDifferenceDestination = next;
                                  if (next === "storeCredit" && !this._giftCardId && customerStoreCreditCards[0]) {
                                    this._giftCardId = customerStoreCreditCards[0].id;
                                  }
                                  this._errorMessage = null;
                                }}
                              ></uui-select>
                            </uui-form-layout-item>

                            ${isExchangeStoreCredit
                              ? html`
                                  <uui-form-layout-item>
                                    <uui-label slot="label" for="exchange-store-credit-target">
                                      ${localizeTerm(
                                        this,
                                        "merchelloReturns_targetStoreCreditLabel",
                                        "Target Store Credit Account",
                                      )}
                                    </uui-label>
                                    <uui-select
                                      id="exchange-store-credit-target"
                                      label=${localizeTerm(
                                        this,
                                        "merchelloReturns_targetStoreCreditLabel",
                                        "Target Store Credit Account",
                                      )}
                                      .options=${exchangeStoreCreditCardOptions}
                                      @change=${(e: Event) => (this._giftCardId = (e.target as HTMLSelectElement).value)}
                                    ></uui-select>
                                  </uui-form-layout-item>
                                `
                              : nothing}
                          `
                        : nothing}
                    `
                  : nothing}

                ${showPaymentControls && paymentOptions.length > 0
                  ? html`
                      <uui-form-layout-item>
                        <uui-label slot="label" for="refund-payment-select">
                          ${localizeTerm(this, "merchelloReturns_refundTargetPaymentLabel", "Payment to Refund")}
                        </uui-label>
                        <uui-select
                          id="refund-payment-select"
                          label=${localizeTerm(this, "merchelloReturns_refundTargetPaymentLabel", "Payment to Refund")}
                          .options=${paymentOptions}
                          @change=${(e: Event) => {
                            this._paymentId = (e.target as HTMLSelectElement).value;
                            this._isManualRefund = false;
                          }}
                        ></uui-select>
                      </uui-form-layout-item>

                      ${supportsAutomaticRefund
                        ? html`
                            <uui-form-layout-item>
                              <uui-label slot="label" for="settlement-manual-refund">
                                ${localizeTerm(this, "merchelloReturns_manualRefundLabel", "Manual Refund")}
                              </uui-label>
                              <uui-checkbox
                                id="settlement-manual-refund"
                                label=${localizeTerm(
                                  this,
                                  "merchelloReturns_manualRefundCheckbox",
                                  "Record as manual / offline refund without calling payment provider",
                                )}
                                ?checked=${this._isManualRefund}
                                @change=${(e: Event) => (this._isManualRefund = (e.target as HTMLInputElement).checked)}
                              >
                                ${localizeTerm(
                                  this,
                                  "merchelloReturns_manualRefundCheckbox",
                                  "Record as manual / offline refund without calling payment provider",
                                )}
                              </uui-checkbox>
                            </uui-form-layout-item>
                          `
                        : nothing}
                    `
                  : nothing}

                ${!isEvenExchange
                  ? html`
                      <div class="form-grid">
                        ${isResume
                          ? nothing
                          : html`
                              <uui-form-layout-item>
                                <uui-label slot="label" for="settlement-restocking-fee">
                                  ${localizeTerm(this, "merchelloReturns_restockingFeeLabel", "Restocking fee")}
                                </uui-label>
                                <uui-input
                                  id="settlement-restocking-fee"
                                  type="number"
                                  step=${currencyStep}
                                  min="0"
                                  ?disabled=${isOverrideActive}
                                  label=${localizeTerm(this, "merchelloReturns_restockingFeeLabel", "Restocking fee")}
                                  .value=${this._restockingFeeInput}
                                  @input=${(e: Event) => {
                                    this._restockingFeeInput = (e.target as HTMLInputElement).value;
                                    this._defaultRestockingFeeApplied = false;
                                  }}
                                ></uui-input>
                              </uui-form-layout-item>
                            `}

                        <uui-form-layout-item>
                          <uui-label slot="label" for="settlement-override-amount">
                            ${localizeTerm(this, "merchelloReturns_overrideAmountLabel", "Override Amount (Optional)")}
                          </uui-label>
                          <uui-input
                            id="settlement-override-amount"
                            type="number"
                            step=${currencyStep}
                            min="0"
                            label=${localizeTerm(this, "merchelloReturns_overrideAmountLabel", "Override Amount (Optional)")}
                            placeholder=${localizeTerm(this, "merchelloReturns_autoCalculatedPlaceholder", "Auto-calculated")}
                            .value=${this._overrideAmountInput}
                            @input=${(e: Event) => (this._overrideAmountInput = (e.target as HTMLInputElement).value)}
                          ></uui-input>
                        </uui-form-layout-item>
                      </div>
                    `
                  : nothing}

                <uui-form-layout-item>
                  <uui-label slot="label" for="settlement-reason">
                    ${localizeTerm(this, "merchelloReturns_refundReasonLabel", "Settlement / Refund Reason")}
                  </uui-label>
                  <uui-input
                    id="settlement-reason"
                    label=${localizeTerm(this, "merchelloReturns_refundReasonLabel", "Settlement / Refund Reason")}
                    placeholder=${localizeTerm(this, "merchelloReturns_refundReasonPlaceholder", "e.g., Return RMA refund")}
                    .value=${this._reason}
                    @input=${(e: Event) => (this._reason = (e.target as HTMLInputElement).value)}
                  ></uui-input>
                </uui-form-layout-item>

                <uui-form-layout-item>
                  <uui-label slot="label" for="settlement-staff-notes">
                    ${localizeTerm(this, "merchelloReturns_staffNotesLabel", "Staff Notes (Internal)")}
                  </uui-label>
                  <uui-textarea
                    id="settlement-staff-notes"
                    rows="3"
                    label=${localizeTerm(this, "merchelloReturns_staffNotesLabel", "Staff Notes (Internal)")}
                    .value=${this._staffNotes}
                    @input=${(e: Event) => (this._staffNotes = (e.target as HTMLTextAreaElement).value)}
                  ></uui-textarea>
                </uui-form-layout-item>
              </form>
            </uui-form>
          </uui-box>
        </div>

        <div slot="actions">
          <uui-button
            look="secondary"
            label=${localizeTerm(this, "merchelloCommon_cancel", "Cancel")}
            @click=${this._handleCancel}
          >
            ${localizeTerm(this, "merchelloCommon_cancel", "Cancel")}
          </uui-button>
          <uui-button
            type="submit"
            form="process-return-refund-form"
            look="primary"
            color="positive"
            label=${localizeTerm(this, "merchelloReturns_confirmSettlementButton", "Complete Settlement")}
            .state=${this._isSaving ? "waiting" : undefined}
            ?disabled=${this._isSaving || missingPaymentForRefund || Boolean(ceilingWarning)}
          >
            ${this._isSaving
              ? localizeTerm(this, "merchelloCommon_saving", "Saving...")
              : localizeTerm(this, "merchelloReturns_confirmSettlementButton", "Complete Settlement")}
          </uui-button>
        </div>
      </umb-body-layout>
    `;
  }

  static override readonly styles = [
    modalLayoutStyles,
    css`
      code[slot="description"] {
        color: var(--uui-color-text-alt);
      }

      :host {
        --merchello-modal-min-width: 100%;
      }

      form {
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-2);
      }

      .error-banner,
      .info-banner,
      .warning-banner {
        display: flex;
        align-items: center;
        gap: var(--uui-size-space-2);
        padding: var(--uui-size-space-3) var(--uui-size-space-4);
        border-radius: var(--uui-border-radius);
        font-size: 0.875rem;
        margin-bottom: var(--uui-size-space-2);
      }

      .error-banner {
        background: var(--uui-color-danger-standalone);
        color: var(--uui-color-danger-contrast);
      }

      .warning-banner {
        background: var(--merchello-color-warning-status-background, #8a6500);
        color: #fff;
      }

      .manual-part {
        padding: var(--uui-size-space-4);
        border: 1px solid var(--uui-color-border);
        border-left: 4px solid var(--uui-color-warning-standalone);
        border-radius: var(--uui-border-radius);
        background: var(--uui-color-surface);
        margin-bottom: var(--uui-size-space-2);
        font-size: 0.875rem;
      }

      .manual-part p {
        margin: 0;
      }

      .manual-part ul {
        list-style: none;
        margin: var(--uui-size-space-2) 0;
        padding: 0;
      }

      .manual-part li {
        display: flex;
        justify-content: space-between;
        gap: var(--uui-size-space-3);
      }

      .manual-part code {
        color: var(--uui-color-text-alt);
        overflow-wrap: anywhere;
      }

      .manual-part .hint {
        color: var(--uui-color-text-alt);
      }

      .info-banner {
        background: var(--uui-color-surface-alt);
        border: 1px solid var(--uui-color-border);
        color: var(--uui-color-text);
      }

      .summary-card {
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-2);
        padding: var(--uui-size-space-4);
        border-radius: var(--uui-border-radius);
        background: var(--uui-color-surface-alt);
        border: 1px solid var(--uui-color-border);
      }

      .resume-note {
        margin: 0;
        font-size: 0.875rem;
      }

      .summary-row {
        display: flex;
        justify-content: space-between;
        font-size: 0.875rem;
      }

      .summary-row.total {
        padding-top: var(--uui-size-space-2);
        border-top: 1px solid var(--uui-color-border);
        font-size: 1rem;
      }

      .summary-row.sub {
        font-size: 0.8125rem;
        color: var(--uui-color-text-alt);
      }

      .override-active-row {
        margin-top: var(--uui-size-space-1);
      }

      .override-badge {
        display: inline-block;
        padding: 3px 8px;
        border-radius: var(--uui-border-radius);
        background: var(--merchello-color-warning-status-background, #8a6500);
        color: #fff;
        font-size: 0.78rem;
        font-weight: 600;
      }

      .tabular {
        font-variant-numeric: tabular-nums;
      }

      .form-grid {
        display: grid;
        grid-template-columns: repeat(auto-fit, minmax(180px, 1fr));
        gap: var(--uui-size-space-3);
      }

      .linked-order-chip {
        display: flex;
        align-items: center;
        justify-content: space-between;
        gap: var(--uui-size-space-2);
        padding: var(--uui-size-space-2) var(--uui-size-space-3);
        border-radius: var(--uui-border-radius);
        border: 1px solid var(--uui-color-interactive);
        background: var(--uui-color-surface-alt);
      }

      .exchange-results {
        display: flex;
        flex-direction: column;
        gap: 4px;
        margin-top: var(--uui-size-space-2);
        max-height: 220px;
        overflow-y: auto;
        border: 1px solid var(--uui-color-border);
        border-radius: var(--uui-border-radius);
        padding: var(--uui-size-space-1);
        background: var(--uui-color-surface);
      }

      .exchange-option {
        display: flex;
        align-items: center;
        justify-content: space-between;
        gap: var(--uui-size-space-2);
        padding: var(--uui-size-space-2) var(--uui-size-space-3);
        border: none;
        border-radius: var(--uui-border-radius);
        background: transparent;
        color: var(--uui-color-text);
        cursor: pointer;
        font: inherit;
        font-size: 0.8125rem;
        text-align: start;
      }

      .exchange-option:hover {
        background: var(--uui-color-surface-emphasis);
      }

      .mini-loader {
        display: flex;
        justify-content: center;
        padding: var(--uui-size-space-2);
      }
    `,
  ];
}

export default MerchelloProcessReturnRefundModalElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-process-return-refund-modal": MerchelloProcessReturnRefundModalElement;
  }
}
