import { html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbModalBaseElement } from "@umbraco-cms/backoffice/modal";
import { umbFocus } from "@umbraco-cms/backoffice/lit-element";
import { MerchelloApi } from "@api/merchello-api.js";
import { InvoicePaymentStatus, type OrderListItemDto } from "@orders/types/order.types.js";
import { formatCurrency, formatShortDate } from "@shared/utils/formatting.js";
import { badgeStyles } from "@shared/styles/badge.styles.js";
import { modalLayoutStyles } from "@shared/styles/modal-layout.styles.js";
import { localizeTerm } from "@localization/utils/localize.js";
import {
  ReturnType,
  type ReturnEligibilityDto,
  type ReturnReasonDto,
} from "@returns/types/return.types.js";
import type {
  CreateReturnModalData,
  CreateReturnModalValue,
} from "@returns/modals/create-return-modal.token.js";

interface ReturnLineSelection {
  selected: boolean;
  quantity: number;
  quantityRaw: string;
  reasonId: string;
  customerComments: string;
}

@customElement("merchello-create-return-modal")
export class MerchelloCreateReturnModalElement extends UmbModalBaseElement<
  CreateReturnModalData,
  CreateReturnModalValue
> {
  @state() private _selectedInvoiceId: string | null = null;
  @state() private _selectedInvoiceNumber = "";
  @state() private _orderSearch = "";
  @state() private _orderResults: OrderListItemDto[] = [];
  @state() private _isSearchingOrders = false;

  @state() private _eligibility: ReturnEligibilityDto | null = null;
  @state() private _reasons: ReturnReasonDto[] = [];
  @state() private _reasonsError: string | null = null;
  @state() private _selections: Record<string, ReturnLineSelection> = {};
  @state() private _returnType: ReturnType = ReturnType.Refund;
  @state() private _customerNotes = "";
  @state() private _staffNotes = "";
  @state() private _autoApprove = true;
  @state() private _isLoading = false;
  @state() private _isSaving = false;
  @state() private _errorMessage: string | null = null;

  #orderSearchTimer: number | null = null;
  #orderSearchRequestId = 0;

  override connectedCallback(): void {
    super.connectedCallback();
    if (this.data?.invoiceId) {
      this._selectedInvoiceId = this.data.invoiceId;
      this._selectedInvoiceNumber = this.data.invoiceNumber ?? "";
      void this._loadData(this.data.invoiceId);
    } else {
      void this._searchOrders("");
    }
  }

  override disconnectedCallback(): void {
    if (this.#orderSearchTimer) {
      window.clearTimeout(this.#orderSearchTimer);
      this.#orderSearchTimer = null;
    }
    super.disconnectedCallback();
  }

  private async _searchOrders(query: string): Promise<void> {
    const requestId = ++this.#orderSearchRequestId;
    this._isSearchingOrders = true;
    this._errorMessage = null;
    const { data, error } = await MerchelloApi.getOrders({
      search: query.trim() || undefined,
      page: 1,
      pageSize: 25,
      sortBy: "date",
      sortDir: "desc",
    });
    if (!this.isConnected || requestId !== this.#orderSearchRequestId) return;
    this._isSearchingOrders = false;
    if (error) {
      this._errorMessage = error.message;
      this._orderResults = [];
      return;
    }
    this._orderResults = (data?.items ?? []).filter((o) => !o.isCancelled);
  }

  private _isOrderPaidForReturn(order: OrderListItemDto): boolean {
    if (order.paymentStatus === undefined || order.paymentStatus === null) {
      return true;
    }
    return (
      order.paymentStatus === InvoicePaymentStatus.Paid ||
      order.paymentStatus === InvoicePaymentStatus.PartiallyPaid ||
      order.paymentStatus === InvoicePaymentStatus.PartiallyRefunded
    );
  }

  private _toggleSelectAllEligible(): void {
    if (!this._eligibility) return;
    const eligibleItems = this._eligibility.lineItems.filter((li) => li.isEligible && li.quantityReturnable > 0);
    if (eligibleItems.length === 0) return;

    const allSelected = eligibleItems.every((li) => this._selections[li.lineItemId]?.selected);
    const next: Record<string, ReturnLineSelection> = { ...this._selections };
    for (const item of eligibleItems) {
      const existing = next[item.lineItemId];
      if (!existing) continue;
      next[item.lineItemId] = {
        ...existing,
        selected: !allSelected,
        quantity: !allSelected ? item.quantityReturnable : existing.quantity,
        quantityRaw: !allSelected ? String(item.quantityReturnable) : existing.quantityRaw,
      };
    }
    this._selections = next;
    this._errorMessage = null;
  }

  private _handleOrderSearchInput(e: Event): void {
    const val = (e.target as HTMLInputElement).value;
    this._orderSearch = val;
    if (this.#orderSearchTimer) {
      window.clearTimeout(this.#orderSearchTimer);
    }
    this.#orderSearchTimer = window.setTimeout(() => {
      this.#orderSearchTimer = null;
      void this._searchOrders(this._orderSearch);
    }, 250);
  }

  private _pickOrder(order: OrderListItemDto): void {
    this._selectedInvoiceId = order.id;
    this._selectedInvoiceNumber = order.invoiceNumber;
    this._errorMessage = null;
    void this._loadData(order.id);
  }

  private _changeSelectedOrder(): void {
    this._selectedInvoiceId = null;
    this._selectedInvoiceNumber = "";
    this._eligibility = null;
    this._selections = {};
    this._errorMessage = null;
    void this._searchOrders(this._orderSearch);
  }

  private async _loadData(invoiceId: string): Promise<void> {
    this._isLoading = true;
    this._errorMessage = null;
    this._reasonsError = null;

    const [eligibilityResult, reasonsResult] = await Promise.all([
      MerchelloApi.getReturnEligibility(invoiceId),
      MerchelloApi.getReturnReasons(true),
    ]);

    if (!this.isConnected) return;

    if (eligibilityResult.error || !eligibilityResult.data) {
      this._errorMessage =
        eligibilityResult.error?.message ||
        localizeTerm(
          this,
          "merchelloReturns_failedToLoadEligibility",
          "Failed to load return eligibility.",
        );
      this._isLoading = false;
      return;
    }

    if (reasonsResult.error) {
      this._reasonsError =
        reasonsResult.error.message ||
        localizeTerm(this, "merchelloReturns_failedToLoadReasons", "Failed to load return reasons.");
      this._reasons = [];
    } else {
      this._reasonsError = null;
      this._reasons = reasonsResult.data ?? [];
    }

    const reasons = this._reasons;
    this._eligibility = eligibilityResult.data;

    const defaultReasonId = reasons[0]?.id ?? "";
    const nextSelections: Record<string, ReturnLineSelection> = {};
    for (const item of eligibilityResult.data.lineItems) {
      const initialQty = item.isEligible && item.quantityReturnable > 0 ? 1 : 0;
      nextSelections[item.lineItemId] = {
        selected: false,
        quantity: initialQty,
        quantityRaw: String(initialQty),
        reasonId: defaultReasonId,
        customerComments: "",
      };
    }
    this._selections = nextSelections;
    this._isLoading = false;
  }

  private _updateSelection(lineItemId: string, patch: Partial<ReturnLineSelection>): void {
    const existing = this._selections[lineItemId];
    if (!existing) return;
    this._selections = {
      ...this._selections,
      [lineItemId]: { ...existing, ...patch },
    };
    this._errorMessage = null;
  }

  private _getEstimatedRefundTotal(): number {
    if (!this._eligibility) return 0;
    let total = 0;
    for (const item of this._eligibility.lineItems) {
      const sel = this._selections[item.lineItemId];
      if (sel?.selected && sel.quantity > 0) {
        total += item.effectiveRefundableUnitAmount * sel.quantity;
      }
    }
    return total;
  }

  private _getSelectedCount(): number {
    if (!this._eligibility) return 0;
    return this._eligibility.lineItems.filter((li) => this._selections[li.lineItemId]?.selected).length;
  }

  private async _handleSubmit(e: Event): Promise<void> {
    e.preventDefault();
    if (this._isSaving || !this._eligibility || !this._selectedInvoiceId) return;

    const selectedItems = this._eligibility.lineItems.filter(
      (li) => li.isEligible && this._selections[li.lineItemId]?.selected,
    );

    if (selectedItems.length === 0) {
      this._errorMessage = localizeTerm(
        this,
        "merchelloReturns_selectAtLeastOneItemError",
        "Please select at least one item to return.",
      );
      return;
    }

    const payloadItems = [];
    for (const item of selectedItems) {
      const sel = this._selections[item.lineItemId];
      if (!sel.reasonId) {
        this._errorMessage = localizeTerm(
          this,
          "merchelloReturns_selectReasonForEachItemError",
          "Please select a return reason for every selected item.",
        );
        return;
      }
      const reason = this._reasons.find((r) => r.id === sel.reasonId);
      if (reason?.requiresCustomerComment && !sel.customerComments.trim()) {
        this._errorMessage = localizeTerm(
          this,
          "merchelloReturns_reasonRequiresCommentError",
          'Reason "%0%" requires a comment for %1%.',
          reason.name,
          item.name,
        );
        return;
      }
      const parsed = Number.parseInt(sel.quantityRaw.trim(), 10);
      const qty = Math.max(1, Math.min(item.quantityReturnable, Number.isFinite(parsed) ? parsed : sel.quantity));
      payloadItems.push({
        originalLineItemId: item.lineItemId,
        quantityRequested: qty,
        returnReasonId: sel.reasonId,
        customerComments: sel.customerComments.trim() || null,
      });
    }

    this._isSaving = true;
    this._errorMessage = null;

    const { data, error } = await MerchelloApi.createReturn(this._selectedInvoiceId, {
      returnType: this._returnType,
      customerNotes: this._customerNotes.trim() || null,
      staffNotes: this._staffNotes.trim() || null,
      autoApprove: this._autoApprove,
      lineItems: payloadItems,
    });

    if (!this.isConnected) return;
    this._isSaving = false;

    if (error || !data) {
      this._errorMessage =
        error?.message ||
        localizeTerm(this, "merchelloReturns_failedToCreateReturn", "Failed to create return.");
      return;
    }

    this.value = { created: true, returnData: data };
    this.modalContext?.submit();
  }

  private _handleCancel(): void {
    this.modalContext?.reject();
  }

  private _renderOrderPicker() {
    return html`
      <uui-box
        headline=${localizeTerm(this, "merchelloReturns_selectOrderHeadline", "Select an Order")}
      >
        <p class="picker-intro">
          ${localizeTerm(
            this,
            "merchelloReturns_selectOrderIntro",
            "Search for a paid order by invoice number or customer name to start a return.",
          )}
        </p>

        <uui-input
          ${umbFocus()}
          type="search"
          label=${localizeTerm(this, "merchelloReturns_searchOrdersAria", "Search orders")}
          placeholder=${localizeTerm(
            this,
            "merchelloReturns_searchOrdersPlaceholder",
            "Search by invoice number or customer...",
          )}
          .value=${this._orderSearch}
          @input=${this._handleOrderSearchInput}
        >
          <uui-icon name="icon-search" slot="prepend"></uui-icon>
        </uui-input>

        ${this._isSearchingOrders
          ? html`<div class="loading"><uui-loader></uui-loader></div>`
          : this._orderResults.length === 0
            ? html`
                <p class="muted picker-empty">
                  ${localizeTerm(this, "merchelloReturns_noOrdersFoundForReturn", "No matching orders found.")}
                </p>
              `
            : html`
                <div class="order-picker-list">
                  ${this._orderResults.map((order) => {
                    const isPaid = this._isOrderPaidForReturn(order);
                    return html`
                      <button
                        type="button"
                        class="order-option ${!isPaid ? "ineligible-order" : ""}"
                        ?disabled=${!isPaid}
                        @click=${() => this._pickOrder(order)}
                      >
                        <div class="order-option-main">
                          <div class="order-option-title">
                            <strong>${order.invoiceNumber}</strong>
                            ${!isPaid
                              ? html`
                                  <span class="badge unpaid">
                                    ${order.paymentStatusDisplay ||
                                    localizeTerm(this, "merchelloReturns_unpaidOrderBadge", "Unpaid")}
                                  </span>
                                `
                              : nothing}
                          </div>
                          <span class="muted">${order.customerName}</span>
                        </div>
                        <div class="order-option-meta">
                          <span>${formatShortDate(order.dateCreated)}</span>
                          <strong>${formatCurrency(order.total, order.currencyCode, order.currencySymbol)}</strong>
                        </div>
                      </button>
                    `;
                  })}
                </div>
              `}
      </uui-box>
    `;
  }

  override render() {
    const invoiceLabel = this._eligibility?.invoiceNumber || this._selectedInvoiceNumber || "";
    const headline = invoiceLabel
      ? localizeTerm(this, "merchelloReturns_createReturnForOrderHeadline", "Create Return — %0%", invoiceLabel)
      : localizeTerm(this, "merchelloReturns_createReturnHeadline", "Create Return");

    const returnTypeOptions = [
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

    const estimatedTotal = this._getEstimatedRefundTotal();
    const selectedCount = this._getSelectedCount();
    const eligibleItemsCount =
      this._eligibility?.lineItems.filter((li) => li.isEligible && li.quantityReturnable > 0).length ?? 0;
    const allEligibleSelected = eligibleItemsCount > 0 && selectedCount === eligibleItemsCount;
    const canChangeOrder = !this.data?.invoiceId;

    return html`
      <umb-body-layout headline=${headline}>
        <div id="main">
          ${this._errorMessage
            ? html`<div class="error-banner" role="alert"><uui-icon name="icon-alert"></uui-icon><span>${this._errorMessage}</span></div>`
            : nothing}

          ${!this._selectedInvoiceId
            ? this._renderOrderPicker()
            : this._isLoading
              ? html`<div class="loading"><uui-loader></uui-loader></div>`
              : !this._eligibility
                ? nothing
                : !this._eligibility.isEligible
                  ? html`
                      <uui-box>
                        <div class="info-banner">
                          <uui-icon name="icon-info"></uui-icon>
                          <span>
                            ${this._eligibility.ineligibleReason ||
                            localizeTerm(
                              this,
                              "merchelloReturns_orderNotEligible",
                              "No items on this order are eligible for return.",
                            )}
                          </span>
                        </div>
                        ${canChangeOrder
                          ? html`
                              <div class="change-order-row">
                                <uui-button
                                  look="secondary"
                                  label=${localizeTerm(this, "merchelloReturns_chooseAnotherOrder", "Choose Another Order")}
                                  @click=${this._changeSelectedOrder}
                                >
                                  ${localizeTerm(this, "merchelloReturns_chooseAnotherOrder", "Choose Another Order")}
                                </uui-button>
                              </div>
                            `
                          : nothing}
                      </uui-box>
                    `
                  : html`
                      ${this._reasonsError
                        ? html`
                            <div class="error-banner" role="alert">
                              <uui-icon name="icon-alert"></uui-icon>
                              <span>${this._reasonsError}</span>
                              ${this._selectedInvoiceId
                                ? html`
                                    <uui-button
                                      compact
                                      look="secondary"
                                      label=${localizeTerm(this, "merchelloCommon_retry", "Retry")}
                                      @click=${() => void this._loadData(this._selectedInvoiceId!)}
                                    >
                                      ${localizeTerm(this, "merchelloCommon_retry", "Retry")}
                                    </uui-button>
                                  `
                                : nothing}
                            </div>
                          `
                        : this._reasons.length === 0
                          ? html`
                              <div class="warning-banner" role="alert">
                                <uui-icon name="icon-alert"></uui-icon>
                                <span>
                                  ${localizeTerm(
                                    this,
                                    "merchelloReturns_noActiveReasonsWarning",
                                    "No active return reasons are configured for this store. Add at least one under Store Settings → Return Reasons.",
                                  )}
                                </span>
                              </div>
                            `
                          : nothing}

                      <uui-form>
                        <form id="create-return-form" @submit=${this._handleSubmit}>
                          <uui-box
                            headline=${localizeTerm(this, "merchelloReturns_selectItemsHeading", "Select Items to Return")}
                          >
                            <div slot="header-actions" class="box-header-actions">
                              ${eligibleItemsCount > 1
                                ? html`
                                    <uui-button
                                      compact
                                      look="secondary"
                                      label=${allEligibleSelected
                                        ? localizeTerm(this, "merchelloReturns_clearSelection", "Clear selection")
                                        : localizeTerm(this, "merchelloReturns_selectAllEligible", "Select all eligible")}
                                      @click=${this._toggleSelectAllEligible}
                                    >
                                      ${allEligibleSelected
                                        ? localizeTerm(this, "merchelloReturns_clearSelection", "Clear selection")
                                        : localizeTerm(this, "merchelloReturns_selectAllEligible", "Select all eligible")}
                                    </uui-button>
                                  `
                                : nothing}
                              ${canChangeOrder
                                ? html`
                                    <uui-button
                                      compact
                                      look="secondary"
                                      label=${localizeTerm(this, "merchelloReturns_changeOrder", "Change Order")}
                                      @click=${this._changeSelectedOrder}
                                    >
                                      ${localizeTerm(this, "merchelloReturns_changeOrder", "Change Order")}
                                    </uui-button>
                                  `
                                : nothing}
                            </div>

                            <div class="items-list">
                              ${this._eligibility.lineItems.map((item) => {
                                const sel = this._selections[item.lineItemId];
                                const selectedReason = this._reasons.find((r) => r.id === sel?.reasonId);
                                const reasonOptions = this._reasons.map((r) => ({
                                  name: r.name,
                                  value: r.id,
                                  selected: r.id === sel?.reasonId,
                                }));
                                return html`
                                  <div class="item-card ${sel?.selected ? "selected" : ""} ${!item.isEligible ? "ineligible" : ""}">
                                    <div class="item-header">
                                      <uui-checkbox
                                        label=${item.name}
                                        ?checked=${Boolean(sel?.selected)}
                                        ?disabled=${!item.isEligible}
                                        @change=${(e: Event) =>
                                          this._updateSelection(item.lineItemId, {
                                            selected: (e.target as HTMLInputElement).checked,
                                          })}
                                      >
                                        <strong>${item.name}</strong>
                                      </uui-checkbox>
                                      <span class="item-price">
                                        ${item.formattedEffectiveRefundableUnitAmount}
                                      </span>
                                    </div>
                                    <div class="item-meta">
                                      ${item.sku ? html`<span>${localizeTerm(this, "merchelloCommon_sku", "SKU")}: ${item.sku}</span>` : nothing}
                                      <span>
                                        ${localizeTerm(
                                          this,
                                          "merchelloReturns_returnableQtySummary",
                                          "%0% of %1% returnable",
                                          item.quantityReturnable,
                                          item.quantityOrdered,
                                        )}
                                      </span>
                                      ${item.ineligibleReason ? html`<span class="muted">${item.ineligibleReason}</span>` : nothing}
                                    </div>

                                    ${sel?.selected && item.isEligible
                                      ? html`
                                          <div class="item-fields">
                                            <uui-form-layout-item>
                                              <uui-label slot="label" for=${`create-qty-${item.lineItemId}`}>
                                                ${localizeTerm(this, "merchelloCommon_quantity", "Quantity")}
                                              </uui-label>
                                              <uui-input
                                                id=${`create-qty-${item.lineItemId}`}
                                                type="number"
                                                min="1"
                                                max=${String(item.quantityReturnable)}
                                                label=${localizeTerm(this, "merchelloCommon_quantity", "Quantity")}
                                                .value=${sel.quantityRaw}
                                                @input=${(e: Event) => {
                                                  const rawStr = (e.target as HTMLInputElement).value;
                                                  const parsed = Number.parseInt(rawStr.trim(), 10);
                                                  this._updateSelection(item.lineItemId, {
                                                    quantityRaw: rawStr,
                                                    quantity: Number.isFinite(parsed)
                                                      ? Math.max(1, Math.min(item.quantityReturnable, parsed))
                                                      : sel.quantity,
                                                  });
                                                }}
                                                @blur=${() => {
                                                  const parsed = Number.parseInt(sel.quantityRaw.trim(), 10);
                                                  const clamped = Number.isFinite(parsed)
                                                    ? Math.max(1, Math.min(item.quantityReturnable, parsed))
                                                    : 1;
                                                  this._updateSelection(item.lineItemId, {
                                                    quantity: clamped,
                                                    quantityRaw: String(clamped),
                                                  });
                                                }}
                                              ></uui-input>
                                            </uui-form-layout-item>

                                            <uui-form-layout-item>
                                              <uui-label slot="label" for=${`create-reason-${item.lineItemId}`} required>
                                                ${localizeTerm(this, "merchelloReturns_returnReasonLabel", "Return Reason")}
                                              </uui-label>
                                              <uui-select
                                                id=${`create-reason-${item.lineItemId}`}
                                                label=${localizeTerm(this, "merchelloReturns_returnReasonLabel", "Return Reason")}
                                                .options=${reasonOptions}
                                                @change=${(e: Event) =>
                                                  this._updateSelection(item.lineItemId, {
                                                    reasonId: (e.target as HTMLSelectElement).value,
                                                  })}
                                              ></uui-select>
                                            </uui-form-layout-item>

                                            <uui-form-layout-item class="full-span">
                                              <uui-label slot="label" for=${`create-comment-${item.lineItemId}`} ?required=${Boolean(selectedReason?.requiresCustomerComment)}>
                                                ${localizeTerm(this, "merchelloReturns_itemCommentLabel", "Item Comment")}
                                              </uui-label>
                                              <uui-input
                                                id=${`create-comment-${item.lineItemId}`}
                                                label=${localizeTerm(this, "merchelloReturns_itemCommentLabel", "Item Comment")}
                                                placeholder=${selectedReason?.requiresCustomerComment
                                                  ? localizeTerm(this, "merchelloReturns_commentRequiredPlaceholder", "Required details for this reason...")
                                                  : localizeTerm(this, "merchelloReturns_commentOptionalPlaceholder", "Optional item details...")}
                                                .value=${sel.customerComments}
                                                @input=${(e: Event) =>
                                                  this._updateSelection(item.lineItemId, {
                                                    customerComments: (e.target as HTMLInputElement).value,
                                                  })}
                                              ></uui-input>
                                            </uui-form-layout-item>
                                          </div>
                                        `
                                      : nothing}
                                  </div>
                                `;
                              })}
                            </div>
                          </uui-box>

                          <uui-box headline=${localizeTerm(this, "merchelloReturns_returnOptionsHeadline", "Return Options & Notes")}>
                            <div class="form-grid">
                              <uui-form-layout-item>
                                <uui-label slot="label" for="create-return-type">
                                  ${localizeTerm(this, "merchelloReturns_resolutionTypeLabel", "Resolution Type")}
                                </uui-label>
                                <uui-select
                                  id="create-return-type"
                                  label=${localizeTerm(this, "merchelloReturns_resolutionTypeLabel", "Resolution Type")}
                                  .options=${returnTypeOptions}
                                  @change=${(e: Event) =>
                                    (this._returnType = Number((e.target as HTMLSelectElement).value) as ReturnType)}
                                ></uui-select>
                              </uui-form-layout-item>

                              <uui-form-layout-item>
                                <uui-label slot="label" for="create-auto-approve">
                                  ${localizeTerm(this, "merchelloReturns_autoApproveLabel", "Auto-approve RMA")}
                                </uui-label>
                                <uui-checkbox
                                  id="create-auto-approve"
                                  label=${localizeTerm(this, "merchelloReturns_autoApproveCheckbox", "Immediately mark this return as Approved")}
                                  ?checked=${this._autoApprove}
                                  @change=${(e: Event) => (this._autoApprove = (e.target as HTMLInputElement).checked)}
                                >
                                  ${localizeTerm(this, "merchelloReturns_autoApproveCheckbox", "Immediately mark this return as Approved")}
                                </uui-checkbox>
                              </uui-form-layout-item>
                            </div>

                            <uui-form-layout-item>
                              <uui-label slot="label" for="create-customer-notes">
                                ${localizeTerm(this, "merchelloReturns_customerNotesLabel", "Customer Notes")}
                              </uui-label>
                              <uui-textarea
                                id="create-customer-notes"
                                label=${localizeTerm(this, "merchelloReturns_customerNotesLabel", "Customer Notes")}
                                .value=${this._customerNotes}
                                @input=${(e: Event) => (this._customerNotes = (e.target as HTMLTextAreaElement).value)}
                              ></uui-textarea>
                            </uui-form-layout-item>

                            <uui-form-layout-item>
                              <uui-label slot="label" for="create-staff-notes">
                                ${localizeTerm(this, "merchelloReturns_staffNotesLabel", "Staff Notes (Internal)")}
                              </uui-label>
                              <uui-textarea
                                id="create-staff-notes"
                                label=${localizeTerm(this, "merchelloReturns_staffNotesLabel", "Staff Notes (Internal)")}
                                .value=${this._staffNotes}
                                @input=${(e: Event) => (this._staffNotes = (e.target as HTMLTextAreaElement).value)}
                              ></uui-textarea>
                            </uui-form-layout-item>
                          </uui-box>

                          <div class="summary-bar">
                            <div>
                              <span class="summary-label">
                                ${localizeTerm(this, "merchelloReturns_estimatedItemRefund", "Estimated Item-Level Refund")}
                              </span>
                              <span class="summary-sub">
                                ${localizeTerm(
                                  this,
                                  "merchelloReturns_remainingRefundablePayment",
                                  "Remaining refundable payment: %0%",
                                  this._eligibility.formattedRemainingRefundablePaymentAmount,
                                )}
                              </span>
                            </div>
                            <strong class="summary-value">
                              ${formatCurrency(
                                estimatedTotal,
                                this._eligibility.currencyCode,
                                this._eligibility.currencySymbol,
                              )}
                            </strong>
                          </div>
                        </form>
                      </uui-form>
                    `}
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
            form="create-return-form"
            look="primary"
            color="positive"
            label=${localizeTerm(this, "merchelloReturns_createReturnButton", "Create Return")}
            .state=${this._isSaving ? "waiting" : undefined}
            ?disabled=${this._isLoading || this._isSaving || !this._eligibility?.isEligible || selectedCount === 0 || this._reasons.length === 0}
          >
            ${this._isSaving
              ? localizeTerm(this, "merchelloCommon_creating", "Creating...")
              : localizeTerm(this, "merchelloReturns_createReturnButton", "Create Return")}
          </uui-button>
        </div>
      </umb-body-layout>
    `;
  }

  static override readonly styles = [
    modalLayoutStyles,
    badgeStyles,
    css`
      :host {
        --merchello-modal-min-width: 100%;
      }

      form {
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-4);
      }

      .loading {
        display: flex;
        justify-content: center;
        padding: var(--uui-size-layout-2);
      }

      .picker-intro {
        margin: 0 0 var(--uui-size-space-3) 0;
        color: var(--uui-color-text-alt);
        font-size: 0.875rem;
      }

      .picker-empty {
        margin: var(--uui-size-space-4) 0 0;
        text-align: center;
      }

      .order-picker-list {
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-2);
        margin-top: var(--uui-size-space-3);
      }

      .order-option {
        display: flex;
        align-items: center;
        justify-content: space-between;
        gap: var(--uui-size-space-3);
        padding: var(--uui-size-space-3) var(--uui-size-space-4);
        border: 1px solid var(--uui-color-border);
        border-radius: var(--uui-border-radius);
        background: var(--uui-color-surface);
        color: var(--uui-color-text);
        cursor: pointer;
        text-align: start;
        font: inherit;
        transition: background-color 0.12s ease, border-color 0.12s ease;
      }

      .order-option:hover:not(:disabled) {
        background: var(--uui-color-surface-emphasis);
        border-color: var(--uui-color-interactive);
      }

      .order-option.ineligible-order {
        opacity: 0.6;
        cursor: not-allowed;
      }

      .order-option-title {
        display: flex;
        align-items: center;
        gap: var(--uui-size-space-2);
      }

      .box-header-actions {
        display: flex;
        align-items: center;
        gap: var(--uui-size-space-2);
      }

      .order-option-main,
      .order-option-meta {
        display: flex;
        flex-direction: column;
        gap: 2px;
      }

      .order-option-meta {
        text-align: end;
        font-variant-numeric: tabular-nums;
      }

      .change-order-row {
        margin-top: var(--uui-size-space-3);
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

      .items-list {
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-3);
      }

      .item-card {
        border: 1px solid var(--uui-color-border);
        border-radius: var(--uui-border-radius);
        padding: var(--uui-size-space-3) var(--uui-size-space-4);
        background: var(--uui-color-surface);
      }

      .item-card.selected {
        border-color: var(--uui-color-interactive);
        background: var(--uui-color-surface-alt);
      }

      .item-card.ineligible {
        opacity: 0.65;
      }

      .item-header {
        display: flex;
        align-items: center;
        justify-content: space-between;
        gap: var(--uui-size-space-3);
      }

      .item-price {
        font-weight: 600;
        font-variant-numeric: tabular-nums;
        white-space: nowrap;
      }

      .item-meta {
        display: flex;
        flex-wrap: wrap;
        gap: var(--uui-size-space-3);
        margin-top: var(--uui-size-space-1);
        font-size: 0.8125rem;
        color: var(--uui-color-text-alt);
      }

      .item-fields {
        display: grid;
        grid-template-columns: 120px 1fr;
        gap: var(--uui-size-space-3);
        margin-top: var(--uui-size-space-3);
        padding-top: var(--uui-size-space-3);
        border-top: 1px solid var(--uui-color-border);
      }

      .item-fields .full-span {
        grid-column: 1 / -1;
      }

      .form-grid {
        display: grid;
        grid-template-columns: repeat(auto-fit, minmax(220px, 1fr));
        gap: var(--uui-size-space-3);
      }

      .summary-bar {
        display: flex;
        align-items: center;
        justify-content: space-between;
        gap: var(--uui-size-space-3);
        padding: var(--uui-size-space-4);
        background: var(--uui-color-surface-alt);
        border: 1px solid var(--uui-color-border);
        border-radius: var(--uui-border-radius);
      }

      .summary-label {
        display: block;
        font-weight: 600;
      }

      .summary-sub {
        display: block;
        font-size: 0.8125rem;
        color: var(--uui-color-text-alt);
      }

      .summary-value {
        font-size: 1.125rem;
        font-variant-numeric: tabular-nums;
      }

      .muted {
        color: var(--uui-color-text-alt);
        font-size: 0.8125rem;
      }
    `,
  ];
}

export default MerchelloCreateReturnModalElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-create-return-modal": MerchelloCreateReturnModalElement;
  }
}
