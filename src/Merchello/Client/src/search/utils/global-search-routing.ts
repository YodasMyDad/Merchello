import {
  getCustomerDetailHref,
  getDiscountDetailHref,
  getDraftOrdersListHref,
  getOrderDetailHref,
  getProductDetailHref,
  MERCHELLO_SECTION_PATH,
} from "@shared/utils/navigation.js";
import { MERCHELLO_GLOBAL_SEARCH_ENTITY_TYPES } from "@search/constants.js";
import type {
  BackofficeGlobalSearchItemDto,
  MerchelloSearchResultItemModel,
} from "@search/types/global-search.types.js";

export function resolveGlobalSearchItemHref(entityType: string, id: string): string {
  switch (entityType) {
    case MERCHELLO_GLOBAL_SEARCH_ENTITY_TYPES.product:
      return getProductDetailHref(id);
    case MERCHELLO_GLOBAL_SEARCH_ENTITY_TYPES.order:
      return getOrderDetailHref(id);
    case MERCHELLO_GLOBAL_SEARCH_ENTITY_TYPES.customer:
      return getCustomerDetailHref(id);
    case MERCHELLO_GLOBAL_SEARCH_ENTITY_TYPES.discount:
      return getDiscountDetailHref(id);
    case MERCHELLO_GLOBAL_SEARCH_ENTITY_TYPES.draftOrder:
      return getDraftOrdersListHref(id);
    default:
      return `${MERCHELLO_SECTION_PATH}/dashboard/overview`;
  }
}

export function mapBackofficeGlobalSearchItem(
  dto: BackofficeGlobalSearchItemDto,
): MerchelloSearchResultItemModel {
  return {
    unique: dto.id,
    entityType: dto.entityType,
    name: dto.name,
    href: resolveGlobalSearchItemHref(dto.entityType, dto.id),
    subtitle: dto.subtitle ?? undefined,
    icon: dto.icon || "icon-box",
    statusLabel: dto.statusLabel ?? undefined,
    statusCssClass: dto.statusCssClass ?? undefined,
  };
}
