import { UmbModalToken } from "@umbraco-cms/backoffice/modal";
import type { CustomOrderStatusDto } from "@orders/types/order.types.js";

export interface CustomOrderStatusModalData {
  status?: CustomOrderStatusDto;
  nextSortOrder: number;
}

export interface CustomOrderStatusModalValue {
  isSaved: boolean;
}

export const MERCHELLO_CUSTOM_ORDER_STATUS_MODAL = new UmbModalToken<
  CustomOrderStatusModalData,
  CustomOrderStatusModalValue
>("Merchello.CustomOrderStatus.Modal", {
  modal: {
    type: "sidebar",
    size: "small",
  },
});
