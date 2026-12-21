import { LitElement, html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, property } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { merchelloTableStyles } from "@shared/styles/table.styles.js";
import { badgeStyles } from "@shared/styles/badge.styles.js";
import { localizeTerm } from "@localization/utils/localize.js";
import {
  isConditionResellable,
  ReturnLineItemCondition,
  type ReturnLineItemDto,
} from "@returns/types/return.types.js";

@customElement("merchello-return-line-items")
export class MerchelloReturnLineItemsElement extends UmbElementMixin(LitElement) {
  @property({ type: Array })
  items: ReturnLineItemDto[] = [];

  private _getConditionLabel(condition: ReturnLineItemCondition, fallback: string): string {
    switch (condition) {
      case ReturnLineItemCondition.New:
        return localizeTerm(this, "merchelloReturns_conditionNewShort", "New");
      case ReturnLineItemCondition.LikeNew:
        return localizeTerm(this, "merchelloReturns_conditionLikeNew", "Like New");
      case ReturnLineItemCondition.Used:
        return localizeTerm(this, "merchelloReturns_conditionUsed", "Used");
      case ReturnLineItemCondition.Damaged:
        return localizeTerm(this, "merchelloReturns_conditionDamagedShort", "Damaged");
      case ReturnLineItemCondition.Defective:
        return localizeTerm(this, "merchelloReturns_conditionDefectiveShort", "Defective");
      default:
        return fallback || localizeTerm(this, "merchelloReturns_conditionPending", "Uninspected");
    }
  }

  private _getConditionBadgeClass(condition: ReturnLineItemCondition): string {
    switch (condition) {
      case ReturnLineItemCondition.New:
      case ReturnLineItemCondition.LikeNew:
        return "positive";
      case ReturnLineItemCondition.Used:
        return "warning";
      case ReturnLineItemCondition.Damaged:
      case ReturnLineItemCondition.Defective:
        return "danger";
      default:
        return "default";
    }
  }

  override render() {
    if (!this.items || this.items.length === 0) {
      return html`
        <p class="empty">
          ${localizeTerm(this, "merchelloReturns_noLineItems", "No return line items.")}
        </p>
      `;
    }

    return html`
      <div class="table-container">
        <uui-table>
          <uui-table-head>
            <uui-table-head-cell>${localizeTerm(this, "merchelloReturns_colItem", "Item")}</uui-table-head-cell>
            <uui-table-head-cell>${localizeTerm(this, "merchelloReturns_colReason", "Reason")}</uui-table-head-cell>
            <uui-table-head-cell class="numeric-col">${localizeTerm(this, "merchelloReturns_colRequestedQty", "Requested")}</uui-table-head-cell>
            <uui-table-head-cell class="numeric-col">${localizeTerm(this, "merchelloReturns_colReceivedQty", "Received")}</uui-table-head-cell>
            <uui-table-head-cell class="numeric-col">${localizeTerm(this, "merchelloReturns_colRestockedQty", "Restocked")}</uui-table-head-cell>
            <uui-table-head-cell>${localizeTerm(this, "merchelloReturns_colCondition", "Condition")}</uui-table-head-cell>
            <uui-table-head-cell class="numeric-col">${localizeTerm(this, "merchelloReturns_colUnitPrice", "Unit Price")}</uui-table-head-cell>
            <uui-table-head-cell class="numeric-col">${localizeTerm(this, "merchelloReturns_colRefund", "Refund")}</uui-table-head-cell>
          </uui-table-head>
          ${this.items.map(
            (li) => html`
              <uui-table-row>
                <uui-table-cell>
                  <div class="item-name">${li.name || localizeTerm(this, "merchelloCommon_unknown", "Unknown")}</div>
                  <div class="item-meta-line">
                    ${li.sku ? html`<span class="item-sku">${li.sku}</span>` : nothing}
                    ${li.warehouseName ? html`<span class="item-warehouse">${li.warehouseName}</span>` : nothing}
                  </div>
                </uui-table-cell>
                <uui-table-cell>
                  <div>${li.returnReasonName || "—"}</div>
                  ${li.customerComments ? html`<div class="item-comment">"${li.customerComments}"</div>` : nothing}
                </uui-table-cell>
                <uui-table-cell class="numeric-col">${li.quantityRequested}</uui-table-cell>
                <uui-table-cell class="numeric-col">${li.quantityReceived}</uui-table-cell>
                <uui-table-cell class="numeric-col">
                  <div>${li.quantityRestocked}</div>
                  ${li.isOrderShipped === false
                    ? html`
                        <div class="restock-note">
                          ${localizeTerm(this, "merchelloReturns_notRestockableUnshipped", "Not shipped")}
                        </div>
                      `
                    : li.condition !== ReturnLineItemCondition.Unknown && !isConditionResellable(li.condition)
                      ? html`
                          <div class="restock-note">
                            ${localizeTerm(
                              this,
                              "merchelloReturns_notRestockableDamaged",
                              "Not restockable (Damaged/Defective)",
                            )}
                          </div>
                        `
                      : nothing}
                </uui-table-cell>
                <uui-table-cell class="nowrap-col">
                  <span class="badge ${this._getConditionBadgeClass(li.condition)}">
                    ${this._getConditionLabel(li.condition, li.conditionLabel)}
                  </span>
                </uui-table-cell>
                <uui-table-cell class="numeric-col">${li.formattedUnitPrice}</uui-table-cell>
                <uui-table-cell class="numeric-col"><strong>${li.formattedRefundAmount}</strong></uui-table-cell>
              </uui-table-row>
            `,
          )}
        </uui-table>
      </div>
    `;
  }

  static override readonly styles = [
    merchelloTableStyles,
    badgeStyles,
    css`
      :host {
        display: block;
      }

      .item-name {
        font-weight: 600;
        color: var(--uui-color-text);
      }

      .item-meta-line {
        display: flex;
        align-items: center;
        flex-wrap: wrap;
        gap: var(--uui-size-space-2);
        margin-top: 2px;
      }

      .item-sku {
        font-size: 0.78rem;
        color: var(--uui-color-text-alt);
        font-family: var(--uui-font-monospace, monospace);
      }

      .item-warehouse {
        font-size: 0.75rem;
        color: var(--uui-color-text-alt);
      }

      .item-comment {
        font-size: 0.8125rem;
        color: var(--uui-color-text-alt);
        font-style: italic;
        margin-top: 2px;
      }

      .restock-note {
        font-size: 0.72rem;
        color: var(--uui-color-text-alt);
        white-space: nowrap;
        margin-top: 2px;
      }

      .empty {
        color: var(--uui-color-text-alt);
        font-style: italic;
        margin: 0;
      }
    `,
  ];
}

export default MerchelloReturnLineItemsElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-return-line-items": MerchelloReturnLineItemsElement;
  }
}
