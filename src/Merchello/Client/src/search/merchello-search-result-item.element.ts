import {
  LitElement,
  css,
  customElement,
  html,
  nothing,
  property,
} from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { localizeStatusLabel, localizeTerm } from "@localization/utils/localize.js";
import { MERCHELLO_GLOBAL_SEARCH_ENTITY_TYPES } from "@search/constants.js";
import type { MerchelloSearchResultItemModel } from "@search/types/global-search.types.js";
import { badgeStyles } from "@shared/styles/badge.styles.js";

@customElement("merchello-search-result-item")
export class MerchelloSearchResultItemElement extends UmbElementMixin(LitElement) {
  @property({ type: Object })
  item?: MerchelloSearchResultItemModel;

  private getEntityTypeLabel(entityType: string): string {
    switch (entityType) {
      case MERCHELLO_GLOBAL_SEARCH_ENTITY_TYPES.product:
        return localizeTerm(this, "merchelloShared_searchEntityProduct", "Product");
      case MERCHELLO_GLOBAL_SEARCH_ENTITY_TYPES.order:
        return localizeTerm(this, "merchelloShared_searchEntityOrder", "Order");
      case MERCHELLO_GLOBAL_SEARCH_ENTITY_TYPES.customer:
        return localizeTerm(this, "merchelloShared_searchEntityCustomer", "Customer");
      case MERCHELLO_GLOBAL_SEARCH_ENTITY_TYPES.discount:
        return localizeTerm(this, "merchelloShared_searchEntityDiscount", "Discount");
      case MERCHELLO_GLOBAL_SEARCH_ENTITY_TYPES.draftOrder:
        return localizeTerm(this, "merchelloShared_searchEntityDraftOrder", "Draft Order");
      default:
        return localizeTerm(this, "merchello_sectionName", "Merchello");
    }
  }

  private getEntityToneClass(entityType: string): string {
    switch (entityType) {
      case MERCHELLO_GLOBAL_SEARCH_ENTITY_TYPES.product:
        return "tone-product";
      case MERCHELLO_GLOBAL_SEARCH_ENTITY_TYPES.order:
        return "tone-order";
      case MERCHELLO_GLOBAL_SEARCH_ENTITY_TYPES.customer:
        return "tone-customer";
      case MERCHELLO_GLOBAL_SEARCH_ENTITY_TYPES.discount:
        return "tone-discount";
      case MERCHELLO_GLOBAL_SEARCH_ENTITY_TYPES.draftOrder:
        return "tone-draft";
      default:
        return "tone-default";
    }
  }

  override render() {
    if (!this.item) {
      return nothing;
    }

    const typeLabel = this.getEntityTypeLabel(this.item.entityType);
    const toneClass = this.getEntityToneClass(this.item.entityType);
    const localizedStatus = this.item.statusLabel
      ? localizeStatusLabel(this, this.item.statusLabel, this.item.statusCssClass)
      : "";
    const statusClass = this.item.statusCssClass
      ? `badge ${this.item.statusCssClass}`
      : "badge default";

    return html`
      <span class="item-icon-badge ${toneClass}" aria-hidden="true">
        <umb-icon class="item-icon" name=${this.item.icon || "icon-box"}></umb-icon>
      </span>
      <div class="item-content">
        <span class="item-name">${this.item.name}</span>
        ${this.item.subtitle
          ? html`<small class="item-subtitle">${this.item.subtitle}</small>`
          : nothing}
      </div>
      <div class="item-meta">
        ${localizedStatus
          ? html`<span class=${statusClass}>${localizedStatus}</span>`
          : nothing}
        <uui-tag look="secondary" class="entity-tag">${typeLabel}</uui-tag>
      </div>
    `;
  }

  static override styles = [
    badgeStyles,
    css`
      :host {
        display: flex;
        align-items: center;
        gap: var(--uui-size-space-3);
        width: 100%;
        padding: var(--uui-size-space-3) var(--uui-size-space-5);
        box-sizing: border-box;
        border-radius: var(--uui-border-radius);
      }

      .item-icon-badge {
        flex-shrink: 0;
        display: inline-flex;
        align-items: center;
        justify-content: center;
        width: 32px;
        height: 32px;
        border-radius: var(--uui-border-radius);
        background: var(--uui-color-surface-alt);
        color: var(--uui-color-text-alt);
      }

      .item-icon-badge.tone-product {
        background: color-mix(in srgb, var(--uui-color-interactive) 12%, transparent);
        color: var(--uui-color-interactive);
      }

      .item-icon-badge.tone-order {
        background: color-mix(in srgb, var(--uui-color-positive) 14%, transparent);
        color: var(--uui-color-positive-emphasis, var(--uui-color-positive));
      }

      .item-icon-badge.tone-customer {
        background: color-mix(in srgb, var(--uui-color-selected) 14%, transparent);
        color: var(--uui-color-selected);
      }

      .item-icon-badge.tone-discount {
        background: color-mix(in srgb, var(--merchello-color-warning-status-background, #8a6500) 14%, transparent);
        color: var(--merchello-color-warning-status-background, #8a6500);
      }

      .item-icon-badge.tone-draft {
        background: color-mix(in srgb, var(--uui-color-default) 12%, transparent);
        color: var(--uui-color-default-standalone, var(--uui-color-default));
      }

      .item-icon {
        font-size: 1rem;
      }

      .item-content {
        flex: 1;
        min-width: 0;
        display: flex;
        flex-direction: column;
        gap: 2px;
      }

      .item-name {
        font-weight: 600;
        color: var(--uui-color-text);
        line-height: 1.3;
        overflow: hidden;
        text-overflow: ellipsis;
        white-space: nowrap;
      }

      .item-subtitle {
        color: var(--uui-color-text-alt);
        font-size: 0.78rem;
        line-height: 1.3;
        overflow: hidden;
        text-overflow: ellipsis;
        white-space: nowrap;
      }

      .item-meta {
        flex-shrink: 0;
        display: inline-flex;
        align-items: center;
        gap: var(--uui-size-space-2);
      }

      .entity-tag {
        font-size: 0.72rem;
      }

      @media (max-width: 480px) {
        :host {
          flex-wrap: wrap;
          padding: var(--uui-size-space-3);
        }

        .item-meta {
          width: 100%;
          padding-inline-start: calc(32px + var(--uui-size-space-3));
        }
      }
    `,
  ];
}

export { MerchelloSearchResultItemElement as element };

declare global {
  interface HTMLElementTagNameMap {
    "merchello-search-result-item": MerchelloSearchResultItemElement;
  }
}
