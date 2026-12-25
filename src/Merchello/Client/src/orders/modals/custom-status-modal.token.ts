import { UmbModalToken } from "@umbraco-cms/backoffice/modal";
import type { CustomOrderStatusDto, FulfillmentOrderDto } from "@orders/types/order.types.js";

export interface CustomStatusModalData {
  /** The order that gets the custom status. */
  order: FulfillmentOrderDto;
  /** A custom status that stands for another order status than the order has. */
  customStatus: CustomOrderStatusDto;
  /** Gets every request, so the page can follow it when the dialog is closed before the answer. */
  onRequest?: (request: Promise<CustomStatusResponse>) => void;
}

export interface CustomStatusResponse {
  data?: CustomOrderStatusDto;
  error?: Error;
}

export interface CustomStatusModalValue {
  /** Whether the order status changed as well, and not only the label. */
  isOrderStatusChanged: boolean;
}

export const MERCHELLO_CUSTOM_STATUS_MODAL = new UmbModalToken<CustomStatusModalData, CustomStatusModalValue>(
  "Merchello.CustomStatus.Modal",
  {
    modal: {
      type: "dialog",
    },
  },
);
