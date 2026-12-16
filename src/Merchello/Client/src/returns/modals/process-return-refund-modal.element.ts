import { html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbModalBaseElement } from "@umbraco-cms/backoffice/modal";
import { MerchelloApi } from "@api/merchello-api.js";
import type { OrderListItemDto } from "@orders/types/order.types.js";
import { formatCurrency, formatShortDate } from "@shared/utils/formatting.js";
import { modalLayoutStyles } from "@shared/styles/modal-layout.styles.js";
import { localizeTerm } from "@localization/utils/localize.js";
import { ReturnType } from "@returns/types/return.types.js";
import type {
  ProcessReturnRefundModalData,
  ProcessReturnRefundModalValue,
} from "@returns/modals/process-return-refund-modal.token.js";

@customElement("merchello-process-return-refund-modal")
export class MerchelloProcessReturnRefundModalElement extends UmbModalBaseElement<
  ProcessReturnRefundModalData,
  ProcessReturnRefundModalValue
> {
  @state() private _returnType: ReturnType = ReturnType.Refund;
  @state() private _paymentId = "";
  @state() private _giftCardId = "";
  @state() private _restockingFeeInput = "0";
  @state() private _overrideAmountInput = "";
  @state() private _includeExchangeDifference = false;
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

  #exchangeSearchTimer: number | null = null;

  override connectedCallback(): void {
    super.connectedCallback();
    const ret = this.data?.returnData;
    if (!ret) return;

    this._returnType = ret.returnType;
    this._staffNotes = ret.staffNotes ?? "";
    this._exchangeInvoiceId = ret.exchangeInvoiceId ?? null;
    this._exchangeInvoiceLabel = ret.exchangeInvoiceNumber ?? "";

    const itemsTotal = this._getItemsTotal();
    if (ret.restockingFee > 0) {
      this._restockingFeeInput = String(ret.restockingFee);
    } else if ((ret.defaultRestockingFeePercentage ?? 0) > 0 && itemsTotal > 0) {
      const calculatedFee = Math.round(itemsTotal * (ret.defaultRestockingFeePercentage! / 100) * 100) / 100;
      this._restockingFeeInput = String(calculatedFee);
    } else {
      this._restockingFeeInput = "0";
    }

    const firstPayment = ret.refundablePayments[0];
    if (firstPayment) {
      this._paymentId = firstPayment.paymentId;
      this._isManualRefund = !firstPayment.supportsAutomaticRefund;
    } else {
      this._isManualRefund = true;
    }

    // Default to existing reloadable store credit card if one exists
    const preferredCard = (ret.customerStoreCreditCards ?? []).find((c) => c.isReloadable);
    if (preferredCard) {
      this._giftCardId = preferredCard.id;
    }
  }

  override disconnectedCallback(): void {
    if (this.#exchangeSearchTimer) {
      window.clearTimeout(this.#exchangeSearchTimer);
      this.#exchangeSearchTimer = null;
    }
    super.disconnectedCallback();
  }

  private _getItemsTotal(): number {
    const ret = this.data?.returnData;
    if (!ret) return 0;
    return ret.lineItems.reduce((sum, li) => sum + li.refundAmount, 0);
  }

  private _getRestockingFee(): number {
    const parsed = Number(this._restockingFeeInput);
    return Number.isFinite(parsed) && parsed >= 0 ? parsed : 0;
  }

  private _getCalculatedNetAmount(): number {
    if (this._returnType === ReturnType.Exchange && !this._includeExchangeDifference) {
      return 0;
    }

    if (this._overrideAmountInput.trim() !== "") {
      const overrideVal = Number(this._overrideAmountInput);
      if (Number.isFinite(overrideVal) && overrideVal >= 0) {
        return overrideVal;
      }
    }
    return Math.max(0, this._getItemsTotal() - this._getRestockingFee());
  }

  private _handleExchangeSearchInput(e: Event): void {
    const val = (e.target as HTMLInputElement).value;
    this._exchangeSearch = val;
    if (this.#exchangeSearchTimer) {
      window.clearTimeout(this.#exchangeSearchTimer);
    }
    if (!val.trim()) {
      this._exchangeResults = [];
      return;
    }
    this.#exchangeSearchTimer = window.setTimeout(() => {
      this.#exchangeSearchTimer = null;
      void this._searchExchangeOrders(val);
    }, 250);
  }

  private async _searchExchangeOrders(query: string): Promise<void> {
    const ret = this.data?.returnData;
    this._isSearchingExchange = true;
    const { data } = await MerchelloApi.getOrders({
      search: query.trim(),
      page: 1,
      pageSize: 8,
      sortBy: "date",
      sortDir: "desc",
    });
    if (!this.isConnected) return;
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

  private async _handleSubmit(e: Event): Promise<void> {
    e.preventDefault();
    const ret = this.data?.returnData;
    if (this._isSaving || !ret) return;

    const isEvenExchange = this._returnType === ReturnType.Exchange && !this._includeExchangeDifference;
    const restockingFee = isEvenExchange ? 0 : this._getRestockingFee();
    const overrideRaw = this._overrideAmountInput.trim();
    const overrideRefundAmount = isEvenExchange
      ? 0
      : overrideRaw !== "" && Number.isFinite(Number(overrideRaw))
        ? Number(overrideRaw)
        : null;

    if (overrideRefundAmount !== null && overrideRefundAmount < 0) {
      this._errorMessage = localizeTerm(
        this,
        "merchelloReturns_negativeRefundError",
        "Refund amount cannot be negative.",
      );
      return;
    }

    const requiresPayment =
      this._returnType === ReturnType.Refund ||
      (this._returnType === ReturnType.Exchange && this._includeExchangeDifference && !this._giftCardId);

    if (requiresPayment && ret.refundablePayments.length === 0) {
      this._errorMessage = localizeTerm(
        this,
        "merchelloReturns_noRefundablePaymentsError",
        "No refundable captured payment is available on this order. Choose Store Credit or Exchange instead.",
      );
      return;
    }

    this._isSaving = true;
    this._errorMessage = null;

    const { data, error } = await MerchelloApi.processReturnRefund(ret.id, {
      returnTypeOverride: this._returnType,
      paymentId: requiresPayment ? this._paymentId || null : null,
      giftCardId:
        this._returnType === ReturnType.StoreCredit ||
        (this._returnType === ReturnType.Exchange && this._includeExchangeDifference && this._giftCardId)
          ? this._giftCardId || null
          : null,
      exchangeInvoiceId: this._returnType === ReturnType.Exchange ? this._exchangeInvoiceId : null,
      restockingFee,
      overrideRefundAmount,
      isManualRefund: requiresPayment ? this._isManualRefund : false,
      reason: this._reason.trim() || null,
      staffNotes: this._staffNotes.trim() || null,
    });

    if (!this.isConnected) return;
    this._isSaving = false;

    if (error || !data) {
      this._errorMessage =
        error?.message ||
        localizeTerm(this, "merchelloReturns_failedToProcessRefund", "Failed to process return settlement.");
      return;
    }

    this.value = { processed: true, returnData: data };
    this.modalContext?.submit();
  }

  private _handleCancel(): void {
    this.modalContext?.reject();
  }

  override render() {
    const ret = this.data?.returnData;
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

    const paymentOptions = ret.refundablePayments.map((p) => ({
      name: `${p.paymentMethod || p.providerAlias || localizeTerm(this, "merchelloReturns_paymentLabel", "Payment")} — ${p.formattedRefundableAmount}${p.transactionId ? ` (${p.transactionId})` : ""}`,
      value: p.paymentId,
      selected: p.paymentId === this._paymentId,
    }));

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

    const selectedPayment = ret.refundablePayments.find((p) => p.paymentId === this._paymentId);
    const itemsTotal = this._getItemsTotal();
    const isEvenExchange = this._returnType === ReturnType.Exchange && !this._includeExchangeDifference;
    const restockingFee = isEvenExchange ? 0 : this._getRestockingFee();
    const netAmount = this._getCalculatedNetAmount();
    const showPaymentControls =
      this._returnType === ReturnType.Refund ||
      (this._returnType === ReturnType.Exchange && this._includeExchangeDifference);
    const missingPaymentForRefund = this._returnType === ReturnType.Refund && paymentOptions.length === 0;

    return html`
      <umb-body-layout headline=${headline}>
        <div id="main">
          ${this._errorMessage
            ? html`<div class="error-banner" role="alert"><uui-icon name="icon-alert"></uui-icon><span>${this._errorMessage}</span></div>`
            : nothing}

          <div class="summary-card">
            <div class="summary-row">
              <span>${localizeTerm(this, "merchelloReturns_itemsSubtotalLabel", "Returned items subtotal")}</span>
              <span class="tabular">${formatCurrency(itemsTotal, ret.currencyCode, ret.currencySymbol)}</span>
            </div>
            ${!isEvenExchange
              ? html`
                  <div class="summary-row">
                    <span>${localizeTerm(this, "merchelloReturns_restockingFeeLabel", "Restocking fee")}</span>
                    <span class="tabular">-${formatCurrency(restockingFee, ret.currencyCode, ret.currencySymbol)}</span>
                  </div>
                `
              : nothing}
            <div class="summary-row total">
              <strong>${localizeTerm(this, "merchelloReturns_netSettlementAmount", "Net settlement amount")}</strong>
              <strong class="tabular">${formatCurrency(netAmount, ret.currencyCode, ret.currencySymbol)}</strong>
            </div>
            ${ret.formattedRemainingUnsettledInvoiceAmount
              ? html`
                  <div class="summary-row sub">
                    <span>${localizeTerm(this, "merchelloReturns_remainingUnsettledInvoice", "Remaining unsettled invoice balance")}</span>
                    <span class="tabular">${ret.formattedRemainingUnsettledInvoiceAmount}</span>
                  </div>
                `
              : nothing}
          </div>

          <uui-box>
            <uui-form>
              <form id="process-return-refund-form" @submit=${this._handleSubmit}>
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

                ${this._returnType === ReturnType.StoreCredit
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

                ${this._returnType === ReturnType.Exchange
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
                                <span><strong>${this._exchangeInvoiceLabel || this._exchangeInvoiceId}</strong></span>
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
                            const match = ret.refundablePayments.find((p) => p.paymentId === this._paymentId);
                            if (match) {
                              this._isManualRefund = !match.supportsAutomaticRefund;
                            }
                          }}
                        ></uui-select>
                      </uui-form-layout-item>

                      <uui-form-layout-item>
                        <uui-label slot="label">
                          ${localizeTerm(this, "merchelloReturns_manualRefundLabel", "Manual Refund")}
                        </uui-label>
                        <uui-checkbox
                          label=${localizeTerm(
                            this,
                            "merchelloReturns_manualRefundCheckbox",
                            "Record as manual / offline refund without calling payment provider",
                          )}
                          ?checked=${this._isManualRefund}
                          ?disabled=${selectedPayment ? !selectedPayment.supportsAutomaticRefund : true}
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

                ${!isEvenExchange
                  ? html`
                      <div class="form-grid">
                        <uui-form-layout-item>
                          <uui-label slot="label" for="settlement-restocking-fee">
                            ${localizeTerm(this, "merchelloReturns_restockingFeeLabel", "Restocking fee")}
                          </uui-label>
                          <uui-input
                            id="settlement-restocking-fee"
                            type="number"
                            step="0.01"
                            min="0"
                            label=${localizeTerm(this, "merchelloReturns_restockingFeeLabel", "Restocking fee")}
                            .value=${this._restockingFeeInput}
                            @input=${(e: Event) => (this._restockingFeeInput = (e.target as HTMLInputElement).value)}
                          ></uui-input>
                        </uui-form-layout-item>

                        <uui-form-layout-item>
                          <uui-label slot="label" for="settlement-override-amount">
                            ${localizeTerm(this, "merchelloReturns_overrideAmountLabel", "Override Amount (Optional)")}
                          </uui-label>
                          <uui-input
                            id="settlement-override-amount"
                            type="number"
                            step="0.01"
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
            ?disabled=${this._isSaving || missingPaymentForRefund}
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
