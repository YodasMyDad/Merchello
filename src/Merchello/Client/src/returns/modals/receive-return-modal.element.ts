import { html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbModalBaseElement } from "@umbraco-cms/backoffice/modal";
import { MerchelloApi } from "@api/merchello-api.js";
import { formatCurrency, getCurrencyDecimalPlaces } from "@shared/utils/formatting.js";
import { modalLayoutStyles } from "@shared/styles/modal-layout.styles.js";
import { localizeTerm } from "@localization/utils/localize.js";
import {
  ReturnLineItemCondition,
  getExpectedReturnCondition,
  isConditionResellable,
} from "@returns/types/return.types.js";
import type {
  ReceiveReturnModalData,
  ReceiveReturnModalValue,
} from "@returns/modals/receive-return-modal.token.js";

interface ReceiveLineState {
  quantityReceived: number;
  quantityRaw: string;
  condition: ReturnLineItemCondition;
  shouldRestock: boolean;
}

@customElement("merchello-receive-return-modal")
export class MerchelloReceiveReturnModalElement extends UmbModalBaseElement<
  ReceiveReturnModalData,
  ReceiveReturnModalValue
> {
  @state() private _items: Record<string, ReceiveLineState> = {};
  @state() private _autoRestock = true;
  @state() private _staffNotes = "";
  @state() private _isSaving = false;
  @state() private _errorMessage: string | null = null;

  override connectedCallback(): void {
    super.connectedCallback();
    const ret = this.data?.returnData;
    if (!ret) return;

    this._autoRestock = ret.autoRestockResellableByDefault ?? true;
    this._staffNotes = ret.staffNotes ?? "";
    const next: Record<string, ReceiveLineState> = {};
    for (const li of ret.lineItems) {
      const defaultCondition =
        li.condition !== ReturnLineItemCondition.Unknown
          ? li.condition
          : getExpectedReturnCondition(li.returnReasonName);
      const resellable = isConditionResellable(defaultCondition);
      const initialQty = li.quantityReceived > 0 ? li.quantityReceived : li.quantityRequested;
      next[li.id] = {
        quantityReceived: initialQty,
        quantityRaw: String(initialQty),
        condition: defaultCondition,
        shouldRestock: resellable && li.isOrderShipped !== false ? li.shouldRestock : false,
      };
    }
    this._items = next;
  }

  private _updateItem(id: string, patch: Partial<ReceiveLineState>): void {
    const existing = this._items[id];
    if (!existing) return;
    const updated = { ...existing, ...patch };
    if (!isConditionResellable(updated.condition)) {
      updated.shouldRestock = false;
    }
    this._items = {
      ...this._items,
      [id]: updated,
    };
    this._errorMessage = null;
  }

  private _getTotalReceived(): number {
    const ret = this.data?.returnData;
    if (!ret) return 0;
    return ret.lineItems.reduce((sum, li) => {
      const st = this._items[li.id];
      return sum + (st ? st.quantityReceived : li.quantityRequested);
    }, 0);
  }

  private _getEstimatedReceivedRefundTotal(): number {
    const ret = this.data?.returnData;
    if (!ret) return 0;
    const decimals = getCurrencyDecimalPlaces(ret.currencyCode);
    const factor = Math.pow(10, decimals);
    const total = ret.lineItems.reduce((sum, li) => {
      const st = this._items[li.id];
      const qtyReceived = st ? st.quantityReceived : li.quantityRequested;
      if (qtyReceived <= 0 || li.quantityRequested <= 0) return sum;
      if (qtyReceived >= li.quantityRequested) return sum + li.refundAmount;
      return sum + Math.round(((li.refundAmount * qtyReceived) / li.quantityRequested + Number.EPSILON) * factor) / factor;
    }, 0);
    return Math.round((total + Number.EPSILON) * factor) / factor;
  }

  private async _handleSubmit(e: Event): Promise<void> {
    e.preventDefault();
    const ret = this.data?.returnData;
    if (this._isSaving || !ret) return;
    if (this._getTotalReceived() <= 0) {
      this._errorMessage = localizeTerm(
        this,
        "merchelloReturns_zeroReceivedHint",
        "Enter a received quantity greater than 0 for at least one item before confirming receipt.",
      );
      return;
    }

    const lineItems = ret.lineItems.map((li) => {
      const stateItem = this._items[li.id] ?? {
        quantityReceived: li.quantityRequested,
        quantityRaw: String(li.quantityRequested),
        condition: ReturnLineItemCondition.New,
        shouldRestock: true,
      };
      const parsed = Number.parseInt(stateItem.quantityRaw.trim(), 10);
      const qty = Math.max(
        0,
        Math.min(li.quantityRequested, Number.isFinite(parsed) ? parsed : stateItem.quantityReceived),
      );
      return {
        returnLineItemId: li.id,
        quantityReceived: qty,
        condition: stateItem.condition,
        shouldRestock:
          isConditionResellable(stateItem.condition) && li.isOrderShipped !== false
            ? stateItem.shouldRestock
            : false,
      };
    });

    this._isSaving = true;
    this._errorMessage = null;

    const { data, error } = await MerchelloApi.receiveReturn(ret.id, {
      lineItems,
      autoRestock: this._autoRestock,
      staffNotes: this._staffNotes.trim() || null,
    });

    if (!this.isConnected) return;
    this._isSaving = false;

    if (error || !data) {
      this._errorMessage =
        error?.message ||
        localizeTerm(this, "merchelloReturns_failedToReceiveReturn", "Failed to record received return.");
      return;
    }

    this.value = { received: true, returnData: data };
    this.modalContext?.submit();
  }

  private _handleCancel(): void {
    this.modalContext?.reject();
  }

  override render() {
    const ret = this.data?.returnData;
    const headline = ret
      ? localizeTerm(this, "merchelloReturns_receiveReturnHeadline", "Receive & Inspect %0%", ret.rmaNumber)
      : localizeTerm(this, "merchelloReturns_receiveReturnTitle", "Receive & Inspect Return");

    const conditionChoices: Array<{ value: ReturnLineItemCondition; label: string }> = [
      { value: ReturnLineItemCondition.New, label: localizeTerm(this, "merchelloReturns_conditionNew", "New (Unopened)") },
      { value: ReturnLineItemCondition.LikeNew, label: localizeTerm(this, "merchelloReturns_conditionLikeNew", "Like New") },
      { value: ReturnLineItemCondition.Used, label: localizeTerm(this, "merchelloReturns_conditionUsed", "Used") },
      { value: ReturnLineItemCondition.Damaged, label: localizeTerm(this, "merchelloReturns_conditionDamaged", "Damaged (Non-restockable)") },
      { value: ReturnLineItemCondition.Defective, label: localizeTerm(this, "merchelloReturns_conditionDefective", "Defective (Non-restockable)") },
    ];

    const totalReceived = this._getTotalReceived();
    const estimatedReceivedRefund = this._getEstimatedReceivedRefundTotal();

    return html`
      <umb-body-layout headline=${headline}>
        <div id="main">
          ${this._errorMessage
            ? html`<div class="error-banner" role="alert"><uui-icon name="icon-alert"></uui-icon><span>${this._errorMessage}</span></div>`
            : nothing}

          ${ret
            ? html`
                <uui-form>
                  <form id="receive-return-form" @submit=${this._handleSubmit}>
                    <uui-box headline=${localizeTerm(this, "merchelloReturns_returnedItemsHeadline", "Returned Items")}>
                      <div class="items-list">
                        ${ret.lineItems.map((li) => {
                          const stateItem = this._items[li.id] ?? {
                            quantityReceived: li.quantityRequested,
                            quantityRaw: String(li.quantityRequested),
                            condition: ReturnLineItemCondition.New,
                            shouldRestock: true,
                          };
                          const resellable = isConditionResellable(stateItem.condition);
                          const unshipped = li.isOrderShipped === false;
                          const qtyInputId = `receive-qty-${li.id}`;
                          const condSelectId = `receive-cond-${li.id}`;
                          const restockLabel = unshipped
                            ? localizeTerm(
                                this,
                                "merchelloReturns_unshippedNoRestockHint",
                                "Original order was not shipped (inventory not deducted)",
                              )
                            : resellable
                              ? localizeTerm(this, "merchelloReturns_restockItemCheckbox", "Return to warehouse inventory")
                              : localizeTerm(this, "merchelloReturns_notRestockableHint", "Blocked for damaged/defective items");
                          const options = conditionChoices.map((c) => ({
                            name: c.label,
                            value: String(c.value),
                            selected: c.value === stateItem.condition,
                          }));

                          return html`
                            <div class="item-card">
                              <div class="item-title">
                                <div>
                                  <strong>${li.name || li.sku || localizeTerm(this, "merchelloCommon_unknown", "Unknown")}</strong>
                                  ${li.sku ? html`<span class="sku">${li.sku}</span>` : nothing}
                                </div>
                                <span class="muted">
                                  ${localizeTerm(
                                    this,
                                    "merchelloReturns_requestedQtyBadge",
                                    "Requested: %0%",
                                    li.quantityRequested,
                                  )}
                                </span>
                              </div>
                              <div class="item-controls-row">
                                <uui-form-layout-item>
                                  <uui-label slot="label" for=${qtyInputId}>
                                    ${localizeTerm(this, "merchelloReturns_quantityReceivedLabel", "Qty Received")}
                                  </uui-label>
                                  <uui-input
                                    id=${qtyInputId}
                                    type="number"
                                    min="0"
                                    max=${String(li.quantityRequested)}
                                    label=${localizeTerm(this, "merchelloReturns_quantityReceivedLabel", "Qty Received")}
                                    .value=${stateItem.quantityRaw}
                                    @input=${(e: Event) => {
                                      const rawStr = (e.target as HTMLInputElement).value;
                                      const parsed = Number.parseInt(rawStr.trim(), 10);
                                      this._updateItem(li.id, {
                                        quantityRaw: rawStr,
                                        quantityReceived: Number.isFinite(parsed)
                                          ? Math.max(0, Math.min(li.quantityRequested, parsed))
                                          : stateItem.quantityReceived,
                                      });
                                    }}
                                    @blur=${() => {
                                      const parsed = Number.parseInt(stateItem.quantityRaw.trim(), 10);
                                      const clamped = Number.isFinite(parsed)
                                        ? Math.max(0, Math.min(li.quantityRequested, parsed))
                                        : 0;
                                      this._updateItem(li.id, {
                                        quantityReceived: clamped,
                                        quantityRaw: String(clamped),
                                      });
                                    }}
                                  ></uui-input>
                                </uui-form-layout-item>

                                <uui-form-layout-item>
                                  <uui-label slot="label" for=${condSelectId}>
                                    ${localizeTerm(this, "merchelloReturns_conditionLabel", "Condition")}
                                  </uui-label>
                                  <uui-select
                                    id=${condSelectId}
                                    label=${localizeTerm(this, "merchelloReturns_conditionLabel", "Condition")}
                                    .options=${options}
                                    @change=${(e: Event) => {
                                      const condition = Number(
                                        (e.target as HTMLSelectElement).value,
                                      ) as ReturnLineItemCondition;
                                      this._updateItem(li.id, {
                                        condition,
                                        shouldRestock: isConditionResellable(condition) && !unshipped,
                                      });
                                    }}
                                  ></uui-select>
                                </uui-form-layout-item>
                              </div>

                              <div class="item-restock-row">
                                <uui-checkbox
                                  .label=${restockLabel}
                                  ?checked=${stateItem.shouldRestock && resellable && !unshipped}
                                  ?disabled=${!resellable || unshipped || stateItem.quantityReceived === 0}
                                  @change=${(e: Event) =>
                                    this._updateItem(li.id, {
                                      shouldRestock: (e.target as HTMLInputElement).checked,
                                    })}
                                >
                                  ${restockLabel}
                                </uui-checkbox>
                              </div>
                            </div>
                          `;
                        })}
                      </div>

                      <div class="receipt-summary-bar">
                        <span>
                          ${localizeTerm(this, "merchelloReturns_updatedRefundEstimate", "Updated item refund total")}
                        </span>
                        <strong class="tabular">
                          ${formatCurrency(estimatedReceivedRefund, ret.currencyCode, ret.currencySymbol)}
                        </strong>
                      </div>

                      ${totalReceived === 0
                        ? html`
                            <p class="zero-received-hint" role="status">
                              ${localizeTerm(
                                this,
                                "merchelloReturns_zeroReceivedHint",
                                "Enter a received quantity greater than 0 for at least one item before confirming receipt.",
                              )}
                            </p>
                          `
                        : nothing}
                    </uui-box>

                    <uui-box headline=${localizeTerm(this, "merchelloReturns_receiptSettingsHeadline", "Restocking & Inspection Notes")}>
                      <uui-form-layout-item>
                        <uui-label slot="label" for="receive-auto-restock">
                          ${localizeTerm(this, "merchelloReturns_autoRestockLabel", "Automatic Inventory Restock")}
                        </uui-label>
                        <uui-checkbox
                          id="receive-auto-restock"
                          label=${localizeTerm(
                            this,
                            "merchelloReturns_autoRestockCheckbox",
                            "Immediately restock approved resellable items upon receiving",
                          )}
                          ?checked=${this._autoRestock}
                          @change=${(e: Event) => (this._autoRestock = (e.target as HTMLInputElement).checked)}
                        >
                          ${localizeTerm(
                            this,
                            "merchelloReturns_autoRestockCheckbox",
                            "Immediately restock approved resellable items upon receiving",
                          )}
                        </uui-checkbox>
                      </uui-form-layout-item>

                      <uui-form-layout-item>
                        <uui-label slot="label" for="receive-notes">
                          ${localizeTerm(this, "merchelloReturns_inspectionNotesLabel", "Inspection / Staff Notes")}
                        </uui-label>
                        <uui-textarea
                          id="receive-notes"
                          rows="3"
                          label=${localizeTerm(this, "merchelloReturns_inspectionNotesLabel", "Inspection / Staff Notes")}
                          .value=${this._staffNotes}
                          @input=${(e: Event) => (this._staffNotes = (e.target as HTMLTextAreaElement).value)}
                        ></uui-textarea>
                      </uui-form-layout-item>
                    </uui-box>
                  </form>
                </uui-form>
              `
            : nothing}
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
            form="receive-return-form"
            look="primary"
            color="positive"
            label=${localizeTerm(this, "merchelloReturns_confirmReceiveButton", "Confirm Receipt")}
            .state=${this._isSaving ? "waiting" : undefined}
            ?disabled=${this._isSaving || totalReceived <= 0}
          >
            ${this._isSaving
              ? localizeTerm(this, "merchelloCommon_saving", "Saving...")
              : localizeTerm(this, "merchelloReturns_confirmReceiveButton", "Confirm Receipt")}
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
        gap: var(--uui-size-space-4);
      }

      .error-banner {
        display: flex;
        align-items: center;
        gap: var(--uui-size-space-2);
        padding: var(--uui-size-space-3) var(--uui-size-space-4);
        border-radius: var(--uui-border-radius);
        background: var(--uui-color-danger-standalone);
        color: var(--uui-color-danger-contrast);
        font-size: 0.875rem;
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
        background: var(--uui-color-surface-alt);
      }

      .item-title {
        display: flex;
        justify-content: space-between;
        align-items: flex-start;
        gap: var(--uui-size-space-2);
        margin-bottom: var(--uui-size-space-3);
      }

      .sku {
        display: block;
        font-size: 0.78rem;
        color: var(--uui-color-text-alt);
        font-family: var(--uui-font-monospace, monospace);
      }

      .item-controls-row {
        display: grid;
        grid-template-columns: 140px minmax(0, 1fr);
        gap: var(--uui-size-space-3);
        align-items: start;
      }

      .item-restock-row {
        margin-top: var(--uui-size-space-3);
        padding-top: var(--uui-size-space-2);
        border-top: 1px solid var(--uui-color-border);
      }

      @media (max-width: 600px) {
        .item-controls-row {
          grid-template-columns: 1fr;
        }
      }

      .muted {
        color: var(--uui-color-text-alt);
        font-size: 0.8125rem;
        white-space: nowrap;
      }

      .receipt-summary-bar {
        display: flex;
        align-items: center;
        justify-content: space-between;
        gap: var(--uui-size-space-3);
        margin-top: var(--uui-size-space-3);
        padding: var(--uui-size-space-3) var(--uui-size-space-4);
        border-radius: var(--uui-border-radius);
        background: var(--uui-color-surface-alt);
        border: 1px solid var(--uui-color-border);
        font-size: 0.875rem;
      }

      .tabular {
        font-variant-numeric: tabular-nums;
      }

      .zero-received-hint {
        margin: var(--uui-size-space-2) 0 0;
        color: var(--uui-color-danger-standalone);
        font-size: 0.8125rem;
      }
    `,
  ];
}

export default MerchelloReceiveReturnModalElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-receive-return-modal": MerchelloReceiveReturnModalElement;
  }
}
