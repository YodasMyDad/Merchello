import { LitElement, html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, property } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { localizeTerm } from "@localization/utils/localize.js";
import {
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

  private _getConditionColor(condition: ReturnLineItemCondition): "default" | "positive" | "warning" | "danger" {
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
      <div class="table-wrapper">
        <uui-table>
          <uui-table-head>
            <uui-table-head-cell>${localizeTerm(this, "merchelloReturns_colItem", "Item")}</uui-table-head-cell>
            <uui-table-head-cell>${localizeTerm(this, "merchelloReturns_colReason", "Reason")}</uui-table-head-cell>
            <uui-table-head-cell>${localizeTerm(this, "merchelloReturns_colQuantities", "Req / Rec / Restock")}</uui-table-head-cell>
            <uui-table-head-cell>${localizeTerm(this, "merchelloReturns_colCondition", "Condition")}</uui-table-head-cell>
            <uui-table-head-cell class="num-col">${localizeTerm(this, "merchelloReturns_colUnitPrice", "Unit Price")}</uui-table-head-cell>
            <uui-table-head-cell class="num-col">${localizeTerm(this, "merchelloReturns_colRefund", "Refund")}</uui-table-head-cell>
          </uui-table-head>
          ${this.items.map(
            (li) => html`
              <uui-table-row>
                <uui-table-cell>
                  <div class="item-name">${li.name || localizeTerm(this, "merchelloCommon_unknown", "Unknown")}</div>
                  ${li.sku ? html`<div class="item-sku">${li.sku}</div>` : nothing}
                </uui-table-cell>
                <uui-table-cell>
                  <div>${li.returnReasonName || "—"}</div>
                  ${li.customerComments ? html`<div class="item-comment">"${li.customerComments}"</div>` : nothing}
                </uui-table-cell>
                <uui-table-cell>
                  <span class="qty-summary">
                    ${li.quantityRequested} / ${li.quantityReceived} / ${li.quantityRestocked}
                  </span>
                </uui-table-cell>
                <uui-table-cell>
                  <uui-tag color=${this._getConditionColor(li.condition)} look="secondary">
                    ${this._getConditionLabel(li.condition, li.conditionLabel)}
                  </uui-tag>
                </uui-table-cell>
                <uui-table-cell class="num-col">${li.formattedUnitPrice}</uui-table-cell>
                <uui-table-cell class="num-col"><strong>${li.formattedRefundAmount}</strong></uui-table-cell>
              </uui-table-row>
            `,
          )}
        </uui-table>
      </div>
    `;
  }

  static override readonly styles = css`
    :host {
      display: block;
    }

    .table-wrapper {
      overflow-x: auto;
      width: 100%;
    }

    uui-table {
      width: 100%;
    }

    uui-table-head-cell,
    uui-table-cell {
      padding: var(--uui-size-space-2) var(--uui-size-space-3);
      min-width: 0;
    }

    .item-name {
      font-weight: 600;
      word-break: break-word;
    }

    .item-sku {
      font-size: 0.78rem;
      color: var(--uui-color-text-alt);
      font-family: var(--uui-font-monospace, monospace);
    }

    .item-comment {
      font-size: 0.8125rem;
      color: var(--uui-color-text-alt);
      font-style: italic;
      margin-top: 2px;
    }

    .qty-summary {
      font-variant-numeric: tabular-nums;
      white-space: nowrap;
    }

    .num-col {
      text-align: end;
      white-space: nowrap;
    }

    .empty {
      color: var(--uui-color-text-alt);
      font-style: italic;
      margin: 0;
    }
  `;
}

export default MerchelloReturnLineItemsElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-return-line-items": MerchelloReturnLineItemsElement;
  }
}
