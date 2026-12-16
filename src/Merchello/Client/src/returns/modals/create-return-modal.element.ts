import { html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbModalBaseElement } from "@umbraco-cms/backoffice/modal";
import { MerchelloApi } from "@api/merchello-api.js";
import { formatCurrency } from "@shared/utils/formatting.js";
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
  reasonId: string;
  customerComments: string;
}

@customElement("merchello-create-return-modal")
export class MerchelloCreateReturnModalElement extends UmbModalBaseElement<
  CreateReturnModalData,
  CreateReturnModalValue
> {
  @state() private _eligibility: ReturnEligibilityDto | null = null;
  @state() private _reasons: ReturnReasonDto[] = [];
  @state() private _selections: Record<string, ReturnLineSelection> = {};
  @state() private _returnType: ReturnType = ReturnType.Refund;
  @state() private _customerNotes = "";
  @state() private _staffNotes = "";
  @state() private _autoApprove = true;
  @state() private _isLoading = true;
  @state() private _isSaving = false;
  @state() private _errorMessage: string | null = null;

  override connectedCallback(): void {
    super.connectedCallback();
    void this._loadData();
  }

  private async _loadData(): Promise<void> {
    const invoiceId = this.data?.invoiceId;
    if (!invoiceId) {
      this._errorMessage = localizeTerm(
        this,
        "merchelloReturns_invoiceNotSpecified",
        "Invoice ID is required.",
      );
      this._isLoading = false;
      return;
    }

    this._isLoading = true;
    this._errorMessage = null;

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

    const reasons = reasonsResult.data ?? [];
    this._eligibility = eligibilityResult.data;
    this._reasons = reasons;

    const defaultReasonId = reasons[0]?.id ?? "";
    const nextSelections: Record<string, ReturnLineSelection> = {};
    for (const item of eligibilityResult.data.lineItems) {
      nextSelections[item.lineItemId] = {
        selected: false,
        quantity: Math.max(1, Math.min(1, item.quantityReturnable)),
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

  private async _handleSubmit(): Promise<void> {
    if (this._isSaving || !this._eligibility || !this.data?.invoiceId) return;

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
      const qty = Math.max(1, Math.min(item.quantityReturnable, Math.floor(sel.quantity)));
      payloadItems.push({
        originalLineItemId: item.lineItemId,
        quantityRequested: qty,
        returnReasonId: sel.reasonId,
        customerComments: sel.customerComments.trim() || null,
      });
    }

    this._isSaving = true;
    this._errorMessage = null;

    const { data, error } = await MerchelloApi.createReturn(this.data.invoiceId, {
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

  override render() {
    const invoiceLabel = this._eligibility?.invoiceNumber || this.data?.invoiceNumber || "";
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

    return html`
      <umb-body-layout headline=${headline}>
        <div class="modal-body">
          ${this._errorMessage
            ? html`<div class="error-banner" role="alert"><uui-icon name="icon-alert"></uui-icon><span>${this._errorMessage}</span></div>`
            : nothing}

          ${this._isLoading
            ? html`<div class="loading"><uui-loader></uui-loader></div>`
            : !this._eligibility
              ? nothing
              : !this._eligibility.isEligible
                ? html`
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
                  `
                : html`
                    <div class="section">
                      <h4>${localizeTerm(this, "merchelloReturns_selectItemsHeading", "Select Items to Return")}</h4>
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
                                        <uui-label slot="label">${localizeTerm(this, "merchelloCommon_quantity", "Quantity")}</uui-label>
                                        <uui-input
                                          type="number"
                                          min="1"
                                          max=${String(item.quantityReturnable)}
                                          label=${localizeTerm(this, "merchelloCommon_quantity", "Quantity")}
                                          .value=${String(sel.quantity)}
                                          @input=${(e: Event) => {
                                            const raw = Number.parseInt((e.target as HTMLInputElement).value, 10);
                                            this._updateSelection(item.lineItemId, {
                                              quantity: Number.isFinite(raw)
                                                ? Math.max(1, Math.min(item.quantityReturnable, raw))
                                                : 1,
                                            });
                                          }}
                                        ></uui-input>
                                      </uui-form-layout-item>

                                      <uui-form-layout-item>
                                        <uui-label slot="label" required>
                                          ${localizeTerm(this, "merchelloReturns_returnReasonLabel", "Return Reason")}
                                        </uui-label>
                                        <uui-select
                                          label=${localizeTerm(this, "merchelloReturns_returnReasonLabel", "Return Reason")}
                                          .options=${reasonOptions}
                                          @change=${(e: Event) =>
                                            this._updateSelection(item.lineItemId, {
                                              reasonId: (e.target as HTMLSelectElement).value,
                                            })}
                                        ></uui-select>
                                      </uui-form-layout-item>

                                      <uui-form-layout-item class="full-span">
                                        <uui-label slot="label" ?required=${Boolean(selectedReason?.requiresCustomerComment)}>
                                          ${localizeTerm(this, "merchelloReturns_itemCommentLabel", "Item Comment")}
                                        </uui-label>
                                        <uui-input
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
                    </div>

                    <div class="section form-grid">
                      <uui-form-layout-item>
                        <uui-label slot="label">
                          ${localizeTerm(this, "merchelloReturns_resolutionTypeLabel", "Resolution Type")}
                        </uui-label>
                        <uui-select
                          label=${localizeTerm(this, "merchelloReturns_resolutionTypeLabel", "Resolution Type")}
                          .options=${returnTypeOptions}
                          @change=${(e: Event) =>
                            (this._returnType = Number((e.target as HTMLSelectElement).value) as ReturnType)}
                        ></uui-select>
                      </uui-form-layout-item>

                      <uui-form-layout-item>
                        <uui-label slot="label">
                          ${localizeTerm(this, "merchelloReturns_autoApproveLabel", "Auto-approve RMA")}
                        </uui-label>
                        <uui-checkbox
                          label=${localizeTerm(this, "merchelloReturns_autoApproveCheckbox", "Immediately mark this return as Approved")}
                          ?checked=${this._autoApprove}
                          @change=${(e: Event) => (this._autoApprove = (e.target as HTMLInputElement).checked)}
                        >
                          ${localizeTerm(this, "merchelloReturns_autoApproveCheckbox", "Immediately mark this return as Approved")}
                        </uui-checkbox>
                      </uui-form-layout-item>
                    </div>

                    <div class="section">
                      <uui-form-layout-item>
                        <uui-label slot="label">
                          ${localizeTerm(this, "merchelloReturns_customerNotesLabel", "Customer Notes")}
                        </uui-label>
                        <uui-textarea
                          label=${localizeTerm(this, "merchelloReturns_customerNotesLabel", "Customer Notes")}
                          .value=${this._customerNotes}
                          @input=${(e: Event) => (this._customerNotes = (e.target as HTMLTextAreaElement).value)}
                        ></uui-textarea>
                      </uui-form-layout-item>

                      <uui-form-layout-item>
                        <uui-label slot="label">
                          ${localizeTerm(this, "merchelloReturns_staffNotesLabel", "Staff Notes (Internal)")}
                        </uui-label>
                        <uui-textarea
                          label=${localizeTerm(this, "merchelloReturns_staffNotesLabel", "Staff Notes (Internal)")}
                          .value=${this._staffNotes}
                          @input=${(e: Event) => (this._staffNotes = (e.target as HTMLTextAreaElement).value)}
                        ></uui-textarea>
                      </uui-form-layout-item>
                    </div>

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
                  `}
        </div>

        <uui-button
          slot="actions"
          look="secondary"
          label=${localizeTerm(this, "merchelloCommon_cancel", "Cancel")}
          @click=${this._handleCancel}
        >
          ${localizeTerm(this, "merchelloCommon_cancel", "Cancel")}
        </uui-button>
        <uui-button
          slot="actions"
          look="primary"
          color="positive"
          label=${localizeTerm(this, "merchelloReturns_createReturnButton", "Create Return")}
          ?disabled=${this._isLoading || this._isSaving || !this._eligibility?.isEligible || selectedCount === 0}
          @click=${() => void this._handleSubmit()}
        >
          ${this._isSaving
            ? localizeTerm(this, "merchelloCommon_creating", "Creating...")
            : localizeTerm(this, "merchelloReturns_createReturnButton", "Create Return")}
        </uui-button>
      </umb-body-layout>
    `;
  }

  static override readonly styles = [
    modalLayoutStyles,
    css`
      .modal-body {
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-4);
      }

      .loading {
        display: flex;
        justify-content: center;
        padding: var(--uui-size-layout-2);
      }

      .error-banner,
      .info-banner {
        display: flex;
        align-items: center;
        gap: var(--uui-size-space-2);
        padding: var(--uui-size-space-3);
        border-radius: var(--uui-border-radius);
        font-size: 0.875rem;
      }

      .error-banner {
        background: var(--uui-color-danger-standalone);
        color: var(--uui-color-danger-contrast);
      }

      .info-banner {
        background: var(--uui-color-surface-alt);
        border: 1px solid var(--uui-color-border);
        color: var(--uui-color-text);
      }

      .section h4 {
        margin: 0 0 var(--uui-size-space-3) 0;
        font-size: 0.95rem;
      }

      .items-list {
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-3);
      }

      .item-card {
        border: 1px solid var(--uui-color-border);
        border-radius: var(--uui-border-radius);
        padding: var(--uui-size-space-3);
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
      }

      .muted {
        color: var(--uui-color-text-alt);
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
