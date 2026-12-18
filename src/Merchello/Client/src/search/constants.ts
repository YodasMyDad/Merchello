export const MERCHELLO_SEARCH_PROVIDER_ALIAS = "Merchello.SearchProvider";
export const MERCHELLO_GLOBAL_SEARCH_ALIAS = "Merchello.GlobalSearch";
export const MERCHELLO_SEARCH_RESULT_ITEM_ALIAS = "Merchello.SearchResultItem";

export const MERCHELLO_GLOBAL_SEARCH_ENTITY_TYPES = {
  product: "merchello-product",
  order: "merchello-order",
  customer: "merchello-customer",
  discount: "merchello-discount",
  draftOrder: "merchello-draft-order",
} as const;

export type MerchelloGlobalSearchEntityType =
  (typeof MERCHELLO_GLOBAL_SEARCH_ENTITY_TYPES)[keyof typeof MERCHELLO_GLOBAL_SEARCH_ENTITY_TYPES];

export const ALL_MERCHELLO_GLOBAL_SEARCH_ENTITY_TYPES: Array<MerchelloGlobalSearchEntityType> = [
  MERCHELLO_GLOBAL_SEARCH_ENTITY_TYPES.product,
  MERCHELLO_GLOBAL_SEARCH_ENTITY_TYPES.order,
  MERCHELLO_GLOBAL_SEARCH_ENTITY_TYPES.customer,
  MERCHELLO_GLOBAL_SEARCH_ENTITY_TYPES.discount,
  MERCHELLO_GLOBAL_SEARCH_ENTITY_TYPES.draftOrder,
];
